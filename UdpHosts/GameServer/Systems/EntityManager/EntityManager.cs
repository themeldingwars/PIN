using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using Aero.Gen;
using Aero.Protocol;
using AeroMessages.GSS.Character;
using AeroMessages.GSS.Character.Event;
using AeroMessages.GSS.Melding.View;
using GameServer.Data;
using GameServer.Entities;
using GameServer.Entities.AreaVisualData;
using GameServer.Entities.Carryable;
using GameServer.Entities.Character;
using GameServer.Entities.Deployable;
using GameServer.Entities.Melding;
using GameServer.Entities.MeldingBubble;
using GameServer.Entities.Outpost;
using GameServer.Entities.Thumper;
using GameServer.Entities.TinyObject;
using GameServer.Entities.Turret;
using GameServer.Entities.Vehicle;
using GameServer.Extensions;
using GameServer.Protocol;
using GameServer.StaticDB;
using GameServer.StaticDB.Records.aptfs;
using GameServer.StaticDB.Records.customdata;
using GameServer.Systems.Aptitude;
using GameServer.Systems.Content;
using GameServer.Systems.Encounters.Encounters;
using GameServer.Systems.Thumping;
using Serilog;
using Shared.Collision.Navigation;
using Shared.Content;
using Shared.Content.Zones;
using Shared.Content.Zones.Encounters;

namespace GameServer.Systems.EntityManager;

public class EntityManager
{
    private const byte _serverId = 31;
    private readonly Shard _shard;
    private readonly ILogger _logger;
    private readonly ulong _updateFlushIntervalMs = 5;
    private readonly ulong _scopeInIntervalMs = 20;
    private readonly int _scopeInsPerInterval = 5;
    private readonly ulong _scopeCheckIntervalMs = 1000;
    private readonly ulong _lifetimeCheckIntervalMs = 1000;
    private readonly ulong _viewChecksumIntervalMs = 250;
    private readonly ConcurrentDictionary<ulong, HashSet<INetworkPlayer>> _scopedPlayersByEntity = new();
    private readonly ConcurrentQueue<ScopeInRequest> _queuedScopeIn = new();
    private readonly Dictionary<INetworkPlayer, int> _scopeInsThisInterval = new();
    private readonly ConcurrentDictionary<ulong, Lifetime> _lifetimeByEntity = new();
    private readonly Dictionary<string, DeployableEntity> _contentDeployables = new();

    // How long a burst lair stays away. A guess, the replays only show lairs that stand.
    private readonly ulong _lairRespawnMs = 300_000;
    private readonly Dictionary<string, ulong> _lairsGoneSince = new();
    private readonly Dictionary<IAeroViewInterface, uint> _viewChecksums = new(ReferenceEqualityComparer.Instance);
    private uint _counter;
    private ulong _lastUpdateFlush;
    private ulong _lastScopeIn;
    private ulong _lastScopeCheck;
    private ulong _lastLifetimeCheck;
    private ulong _lastViewChecksums;
    private bool _hasSpawnedZoneEntities;

    public EntityManager(Shard shard)
    {
        _shard = shard;
        _logger = shard.Logger.ForContext<EntityManager>();
    }

    public int GetNumberOfScopedEntities(IPlayer player)
    {
        return _scopedPlayersByEntity.Values.Count(set => set.Contains(player));
    }

    public bool HasScopedInEntity(ulong entityId, INetworkPlayer player)
    {
        return _scopedPlayersByEntity.TryGetValue(entityId, out var players) && players.Contains(player);
    }

    public CharacterEntity SpawnCharacter(uint typeId, Vector3 position, CharacterEntity owner = null, bool canBleedout = false, byte level = CharacterEntity.DefaultLevel, bool hidden = false, WarpaintPalettes? warpaint = null, Quaternion? orientation = null, bool dropLinks = true)
    {
        var characterEntity = new CharacterEntity(_shard, _shard.GetNextGuid(), owner);
        characterEntity.UsesDropLinks = dropLinks;

        characterEntity.SetHidden(hidden);
        characterEntity.LoadMonster(typeId, level, warpaint);
        characterEntity.CanBleedout = canBleedout;

        // Players see a monster from its CharInfo's scope range, 150 m for most of them, otherwise from the default 100 m
        if (SDBInterface.GetCharInfo(characterEntity.StaticInfo.CharInfoId) is { ScopeRange: > 0f } charInfo)
        {
            characterEntity.Scoping = new ScopingComponent { Range = charInfo.ScopeRange };
        }

        characterEntity.SetCharacterState(CharacterStateData.CharacterStatus.Living, _shard.CurrentTime);
        characterEntity.SetPosition(position);
        if (orientation is { } facing)
        {
            var forward = Vector3.Transform(Vector3.UnitY, facing);
            characterEntity.SetOrientation(facing);
            characterEntity.SetAimDirection(Vector3.Normalize(new Vector3(-forward.X, forward.Y, 0f)));
        }

        characterEntity.SetSpawnPose();
        characterEntity.LimitMoveHeight(_shard.Navigation.ClearanceFor(characterEntity));

        if (!hidden)
        {
            _shard.Physics.CreateDynamicEntity(characterEntity);
            _shard.Physics.RegisterNpcEntity(characterEntity.EntityId);
            _shard.Physics.SetNpcHover(characterEntity.EntityId, characterEntity.HoverHeight);
            if (characterEntity.IsClimber && _shard.Settings.NavMeshClimbers)
            {
                _shard.Physics.SetNpcWalkableSlope(characterEntity.EntityId, NavMeshBuildParams.Climber.WalkableSlopeAngle);
            }
        }

        _shard.CharacterLifecycle.OnCharacterCreated(characterEntity);
        Add(characterEntity.EntityId, characterEntity);
        characterEntity.ActivateDefaultAbilities();
        _shard.Abilities.FireAbilityTrigger(characterEntity.EntityId, AbilityTriggerEvent.Spawn, new AbilityTriggerArgs());
        return characterEntity;
    }

    public VehicleEntity SpawnVehicle(ushort typeId, Vector3 position, Quaternion orientation, CharacterEntity owner, bool autoMount = false)
    {
        var vehicleInfo = SDBUtils.GetDetailedVehicleInfo(typeId);
        var vehicleEntity = new VehicleEntity(_shard, _shard.GetNextGuid(), owner);
        vehicleEntity.Position = position;
        vehicleEntity.Orientation = orientation;
        vehicleEntity.Load(vehicleInfo);
        position.Z += vehicleInfo.SpawnHeight;
        vehicleEntity.SetSpawnPose(new AeroMessages.GSS.Vehicle.Controller.SpawnPoseData()
        {
            Position = position,
            Rotation = orientation,
            Direction = vehicleEntity.AimDirection,
            Time = _shard.CurrentTime,
        });
        vehicleEntity.SetPoseData(new AeroMessages.GSS.Vehicle.Command.MovementInput()
        {
            Position = position,
            Rotation = orientation,
            Direction = vehicleEntity.AimDirection,
            MovementState = 0x1000,
            Time = _shard.CurrentTime,
        });
        vehicleEntity.Scoping = new ScopingComponent() { Range = vehicleInfo.ScopeRange };
        if (owner is { IsPlayerControlled: true })
        {
            vehicleEntity.SetOwningPlayer(owner.Player);
        }

        _shard.Physics.CreateKineticEntity(vehicleEntity);
        _shard.Physics.UpdateEntity(vehicleEntity);

        Add(vehicleEntity.EntityId, vehicleEntity);

        if (owner != null && autoMount)
        {
            vehicleEntity.AddOccupant(owner);
        }

        if (vehicleEntity.SpawnAbility != 0)
        {
            _shard.Abilities.HandleActivateAbility(_shard, vehicleEntity, vehicleEntity.SpawnAbility);
        }

        return vehicleEntity;
    }

    public DeployableEntity SpawnDeployable(uint typeId, Vector3 position, Quaternion orientation, CharacterEntity owner = null, bool useOwnerFaction = false, byte overrideFactionId = 0, uint abilitySrcId = 0)
    {
        var deployableInfo = SDBInterface.GetDeployable(typeId);
        var deployableEntity = new DeployableEntity(_shard, _shard.GetNextGuid(), typeId, abilitySrcId, deployableInfo.Damageresponse, owner);
        var aimDirection = new Vector3(deployableInfo.AimDirection.x, deployableInfo.AimDirection.y, deployableInfo.AimDirection.z);
        deployableEntity.SetPosition(position);
        deployableEntity.SetOrientation(orientation);
        deployableEntity.SetAimDirection(aimDirection);
        deployableEntity.Scale = deployableInfo.Scale;
        var maxHealth = ScaledDeployableHealth(deployableInfo, owner);
        deployableEntity.SetMaxHealth(maxHealth);
        deployableEntity.SetCurrentHealth(maxHealth);
        if (owner != null)
        {
            deployableEntity.SetLevel(owner.EffectiveLevel, 0);
        }

        // The replays show the owner's faction also on deployables whose default is 0, e.g. the Icarus Glider Pad
        var factionId = deployableInfo.DefaultFaction;
        if (useOwnerFaction && owner != null)
        {
            factionId = owner.HostilityInfo.FactionId;
        }
        else if (overrideFactionId != 0)
        {
            factionId = overrideFactionId;
        }

        var hostilityInfo = deployableEntity.HostilityInfo;
        hostilityInfo.FactionId = factionId;
        deployableEntity.SetHostilityInfo(hostilityInfo);

        if (deployableInfo.InteractionType != 0)
        {
            deployableEntity.Interaction = new InteractionComponent()
            {
                Radius = deployableInfo.InteractRadius,
                Height = deployableInfo.InteractHeight,
                CompletedAbilityId = deployableInfo.InteractCompletedAbilityid,
                StartedAbilityId = deployableInfo.InteractAbilityid,
                DurationMs = deployableInfo.InteractionDurationMs,
                Type = (InteractionType)deployableInfo.InteractionType
            };
        }

        if (deployableInfo.ScopeRange != 0)
        {
            // TODO: What does ScopeRange 0 mean? Anyway, it will get a default from the component if so.
            deployableEntity.Scoping = new ScopingComponent() { Range = deployableInfo.ScopeRange };
        }

        deployableEntity.SetVisualInfoGroupIndex(deployableInfo.VisualgroupIdx);
        var collisionId = DeployableCollisionId(deployableInfo, deployableEntity);
        if (collisionId == 0)
        {
            _logger.Warning("Deployable {typeId} info has no collision id, what do?", typeId);
        }

        deployableEntity.Collision = new CollisionComponent() { HitboxCollisionId = collisionId, Scale = deployableInfo.Scale };

        _shard.Physics.CreateKineticEntity(deployableEntity);
        _shard.Physics.UpdateEntity(deployableEntity);
        Add(deployableEntity.EntityId, deployableEntity);

        if (deployableInfo.SpawnAbilityid != 0)
        {
            _shard.Abilities.HandleActivateAbility(_shard, deployableEntity, deployableInfo.SpawnAbilityid);
        }

        if (deployableInfo.ConstructedAbilityid != 0)
        {
            _shard.Post(() => _shard.Abilities.HandleActivateAbility(_shard, deployableEntity, deployableInfo.ConstructedAbilityid), deployableInfo.BuildTimeMs);
        }

        if (deployableInfo.TurretType != 0)
        {
            deployableEntity.Turret = SpawnTurret(deployableInfo.TurretType, deployableEntity);
        }

        if (deployableInfo.PoweredOnAbility != 0)
        {
            deployableEntity.PoweredOnAbility = deployableInfo.PoweredOnAbility;
            var poweredOnAbility = deployableInfo.PoweredOnAbility;

            if (deployableEntity.Turret != null)
            {
                if (poweredOnAbility == 34214)
                {
                    // Fixes AA and Heavy Flak Turrets, taken from Anti-Armor Turret id 3823
                    poweredOnAbility = 40497;
                }
            }

            _shard.Post(
                () =>
                {
                    _logger.ForContext<AbilitySystem>().Information("Deployable: Executing powered on ability {PoweredOnAbility}", poweredOnAbility);
                    _shard.Abilities.HandleActivateAbility(_shard, deployableEntity, poweredOnAbility);
                },
                deployableInfo.BuildTimeMs);
        }

        if (deployableInfo.PoweredOffAbility != 0)
        {
            deployableEntity.PoweredOffAbility = deployableInfo.PoweredOffAbility;
        }

        if (owner != null)
        {
            _shard.Abilities.FireAbilityTrigger(owner.EntityId, AbilityTriggerEvent.DeployableSpawned, new AbilityTriggerArgs(deployableEntity));
        }

        return deployableEntity;
    }

    public TurretEntity SpawnTurret(uint typeId, BaseEntity parent, byte parentChildIndex = 0, byte posture = 0, uint gunnerPoseId = 0)
    {
        return SpawnTurret(typeId, parent, Vector3.Zero, parentChildIndex, posture, gunnerPoseId);
    }

    public TurretEntity SpawnTurret(uint typeId, BaseEntity parent, Vector3 gunnerPoseOffset, byte parentChildIndex = 0, byte posture = 0, uint gunnerPoseId = 0)
    {
        if (posture == 0)
        {
            posture = SDBInterface.GetTurret(typeId).Posture;
        }

        var turretEntity = new TurretEntity(_shard, _shard.GetNextGuid(), typeId, parent, parentChildIndex, posture, gunnerPoseId, gunnerPoseOffset);

        Add(turretEntity.EntityId, turretEntity);

        return turretEntity;
    }

    public MeldingEntity SpawnMelding(string perimiterSetName, ActiveDataStruct activeData)
    {
        var meldingEntity = new MeldingEntity(_shard, _shard.GetNextGuid(), perimiterSetName);
        meldingEntity.SetActiveData(activeData);
        Add(meldingEntity.EntityId, meldingEntity);
        return meldingEntity;
    }

    public AreaVisualDataEntity SpawnAreaVisualData(Vector3 position, ScopingComponent scoping)
    {
        var areaVisualData = new AreaVisualDataEntity(_shard, _shard.GetNextGuid(), position)
        {
            Scoping = scoping,
            Position = position,
        };
        Add(areaVisualData.EntityId, areaVisualData);
        return areaVisualData;
    }

    public OutpostEntity SpawnOutpost(Outpost outpost)
    {
        var outpostEntity = new OutpostEntity(_shard, _shard.GetNextGuid(), outpost);
        Add(outpostEntity.EntityId, outpostEntity);

        if (!_shard.Outposts.TryGetValue(outpost.ZoneId, out var zoneOutposts))
        {
            zoneOutposts = new ConcurrentDictionary<uint, OutpostEntity>();
            _shard.Outposts[outpost.ZoneId] = zoneOutposts;
        }

        zoneOutposts[outpost.Id] = outpostEntity;
        return outpostEntity;
    }

    public ThumperEntity SpawnThumper(
        uint nodeType,
        Vector3 position,
        CharacterEntity owner,
        ResourceNodeBeaconCalldownCommandDef commandDef)
    {
        var beacon = SDBInterface.GetResourceNodeBeacon(commandDef.ResourceNodeBeaconId);
        var level = ThumperRules.AreaLevels(_shard.Content.Outposts, position)?.Min ?? owner.Level;
        var maxHealth = ThumperRules.MaxHealth(commandDef.ResourceNodeBeaconId, level);
        var thumperEntity = new ThumperEntity(_shard, _shard.GetNextGuid(), nodeType, position, owner, commandDef, level, maxHealth);
        thumperEntity.Scale = beacon.Scale;

        // The pose file is the thumper's hitbox like for tiny objects, its body comes when it touches down
        thumperEntity.Collision = new CollisionComponent() { HitboxCollisionId = beacon.PosefileId, Scale = beacon.Scale };

        Add(thumperEntity.EntityId, thumperEntity);
        return thumperEntity;
    }

    public CarryableEntity SpawnCarryable(uint type, Vector3 position)
    {
        var carryableEntity = new CarryableEntity(_shard, _shard.GetNextGuid(), type);
        carryableEntity.SetPosition(position);
        var info = SDBInterface.GetCarryableObject(type);
        if (info != null)
        {
            carryableEntity.AllowFriendlyPickup = info.AllowFriendlyPickup;
            carryableEntity.AllowHostilePickup = info.AllowHostilePickup;
            carryableEntity.CarryableObject_ObserverView.AllowFriendlyPickupProp = info.AllowFriendlyPickup;
            carryableEntity.CarryableObject_ObserverView.AllowHostilePickupProp = info.AllowHostilePickup;

            // The 1962 capture offers carryables as GenericHold, never as Grab
            if (info.PickupByInteraction != 0)
            {
                carryableEntity.Interaction = new InteractionComponent
                {
                    Type = InteractionType.GenericHold,
                    Radius = info.PickupRadius,
                    DurationMs = info.InteractionTimeMs,
                };
            }
        }

        Add(carryableEntity.EntityId, carryableEntity);
        if (info?.CreatedStatusEffect is > 0 and var createdEffect)
        {
            _shard.Abilities.DoApplyEffect(createdEffect, carryableEntity, new Context(_shard, carryableEntity) { InitTime = _shard.CurrentTime, CurrentTime = _shard.CurrentTime });
        }

        return carryableEntity;
    }

    public void RemoveTinyObjects(CharacterEntity container)
    {
        foreach (var tiny in _shard.Entities.Values.OfType<TinyObjectEntity>().Where(tiny => tiny.Container == container).ToList())
        {
            Remove(tiny.EntityId);
        }
    }

    public TinyObjectEntity SpawnTinyObject(uint type, Vector3 position, CharacterEntity container, Context parent = null)
    {
        var containerIndex = container.GetFreeTinyIndex();
        if (containerIndex == BaseAptitudeEntity.InvalidIndex)
        {
            containerIndex = 0;
            var evicted = _shard.Entities.Values.OfType<TinyObjectEntity>().FirstOrDefault(tiny => tiny.Container == container && tiny.ContainerIndex == containerIndex);
            _logger.Warning("{Container} has no free tiny object slot for {Type}, replacing {Evicted} in slot {Index}", container, type, evicted, containerIndex);
            if (evicted != null)
            {
                Remove(evicted.EntityId);
            }
        }

        return PlaceTinyObject(SDBInterface.GetTinyObject(type), position, container, containerIndex, parent);
    }

    public TinyObjectEntity ReplaceTinyObject(TinyObjectEntity tinyObject, uint type, Context parent)
    {
        if (tinyObject.Container is not CharacterEntity container || SDBInterface.GetTinyObject(type) is not { } info)
        {
            _logger.Warning("Can't replace {Tiny} with tiny object {Type}", tinyObject, type);
            return null;
        }

        Remove(tinyObject.EntityId);
        var replacement = PlaceTinyObject(info, tinyObject.Position, container, tinyObject.ContainerIndex, parent);
        replacement.LimitGroup = tinyObject.LimitGroup;
        replacement.SpawnTime = tinyObject.SpawnTime;
        return replacement;
    }

    // TODO: Remove these in favor of using the files
    public void TempSpawnTestEntities()
    {
        // New Eden Coral Forest
        if (_shard.ZoneId == 448)
        {
            // Aero
            var aero = SpawnCharacter(356, new Vector3(167.84642f, 262.20822f, 491.86758f));

            // Battleframe Station
            SpawnDeployable(395, new Vector3(170.84642f, 243.20822f, 491.71597f), new Quaternion(0f, 0f, 0.92874485f, 0.37071964f));

            // Thumper
            _shard.EncounterMan.CreateThumper(20, new Vector3(158.3f, 249.3f, 491.93f), aero, SDBInterface.GetResourceNodeBeaconCalldownCommandDef(766269));

            // Datapad
            SpawnCarryable(26, new Vector3(160.3f, 250.3f, 491.93f));
        }

        // Checkerboard, Harvester/Crash Down
        if (_shard.ZoneId == 12 || _shard.ZoneId == 1003)
        {
            // Battleframe Station
            SpawnDeployable(395, new Vector3(0, 0, 0f), Quaternion.Identity);

            // Battleframe Garage
            SpawnDeployable(44, new Vector3(5, 0, 0f), Quaternion.Identity);

            bool vehicleTest = false;
            bool factionTest = false;
            bool followTest = false;
            bool patrolTest = false;
            bool wanderTest = false;
            bool jukeTest = true;
            bool vendorTest = true;

            if (vendorTest)
            {
                (uint Monster, uint VendorId)[] vendors =
                [
                    (3000, 87), (3009, 93), (3002, 88), (3007, 92), (3003, 89), (3010, 94), (3004, 90), (3012, 96), (3005, 91), (3011, 95),
                    (2874, 98), (3096, 97), (3013, 85), (2873, 110), (3099, 111), (2118, 112), (3098, 113),
                ];
                for (var i = 0; i < vendors.Length; i++)
                {
                    var vendorId = vendors[i].VendorId;
                    var vendor = SpawnCharacter(vendors[i].Monster, new Vector3(-13.5f + (i * 3f), -20f, 0f), orientation: Quaternion.Identity);
                    vendor.Interaction = new InteractionComponent { Type = InteractionType.Vendor, VendorId = vendorId };
                    vendor.SetHostilityInfo(vendor.HostilityInfo with { FactionId = 1 });
                    if (Vendors.VendorCatalog.TryGetTitle(vendorId, out var vendorTitle, out var vendorTitleId))
                    {
                        vendor.SetStaticInfo(vendor.StaticInfo with { DisplayName = vendorTitle, NameLocalizationId = 0, TitleId = vendorTitleId });
                    }

                    if (vendor.NpcMovement is { } vendorMovement)
                    {
                        vendorMovement.Passive = true;
                    }
                }
            }

            if (jukeTest)
            {
                var jukeCenter = new Vector3(0f, 20f, 0f);
                var juker = SpawnCharacter(326, jukeCenter, level: 45, orientation: Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI));
                juker.SetMaxHealth(100000000, true);
                if (juker.NpcMovement is { } jukeMovement)
                {
                    jukeMovement.Passive = true;
                }

                _shard.AI.Patrol(juker, [jukeCenter - new Vector3(3.5f, 0f, 0f), jukeCenter + new Vector3(3.5f, 0f, 0f)], true);
            }

            // Follow-mode demo: a follower NPC trails a leader NPC within a leash radius. Move the leader with the
            // admin `move` command and watch the follower chase, hold, and re-engage as the leader moves.
            if (followTest)
            {
                var leader = SpawnCharacter(290, new Vector3(2f, 15f, 0f));
                var follower = SpawnCharacter(290, new Vector3(6f, 15f, 0f));
                _shard.AI.Follow(follower, leader.EntityId, 10f);
            }

            // Patrol-mode demo: a 1741 NPC walks a hexagonal route (6 waypoints, ~10-unit spacing) in zone 12.
            // Interrupt it with the admin `follow`/`move` commands and it resumes patrol (rejoining the nearest
            // waypoint) once those are cleared.
            if (patrolTest)
            {
                const float hexRadius = 10f;
                var hexCenter = new Vector3(0f, 25f, 0f);
                var route = new Vector3[6];
                for (var i = 0; i < 6; i++)
                {
                    var angle = (MathF.PI / 3f) * i; // 60-degree steps around the center
                    route[i] = hexCenter + new Vector3(MathF.Cos(angle) * hexRadius, MathF.Sin(angle) * hexRadius, 0f);
                }

                var patroller = SpawnCharacter(1741, hexCenter);
                _shard.AI.Patrol(patroller, route);
            }

            // Wander-mode demo: a 2612 NPC roams within a radius of its spawn point, picking a new navmesh spot after
            // each pause. Placed opposite the patrol hexagon (which sits at +Y), on the -Y side of the origin.
            if (wanderTest)
            {
                var wanderCenter = new Vector3(0f, -25f, 0f);
                var wanderer = SpawnCharacter(2612, wanderCenter);
                _shard.AI.Wander(wanderer, wanderCenter, 12f);
            }

            if (vehicleTest)
            {
                var owner = SpawnCharacter(2312, new Vector3(1.5f, 3f, 0f));
                SpawnVehicle(116, new Vector3(-1.5f, 3f, 0f), Quaternion.Identity, owner, false);
                SpawnVehicle(201, new Vector3(-5.5f, 9f, 0f), Quaternion.Identity, owner, false);
            }

            if (factionTest)
            {
                SpawnCharacter(290, new Vector3(1.5f, 15f, 0f)); // Accord Assault (1)
                SpawnCharacter(1196, new Vector3(3.5f, 15f, 0f)); // Chosen Fiend (2)
                SpawnCharacter(528, new Vector3(5.5f, 15f, 0f)); // Melded Aranha (6)
                SpawnCharacter(2342, new Vector3(7.5f, 15f, 0f)); // Aranha (7)
                SpawnCharacter(2407, new Vector3(9.5f, 15f, 0f)); // Tanken Saboteur (17)
                SpawnCharacter(1304, new Vector3(11.5f, 15f, 0f)); // Black Hills Bandit (22)
            }
        }
    }

    public bool TryGetContentDeployable(string contentId, out DeployableEntity deployable)
    {
        return _contentDeployables.TryGetValue(contentId, out deployable);
    }

    public void SpawnZoneEntities(uint zoneId)
    {
        var content = _shard.Content;
        foreach (var deployable in content.Deployables)
        {
            SpawnContentDeployable(deployable);
        }

        foreach (var melding in content.Meldings)
        {
            Vector3[] points = [.. melding.ControlPoints];
            Vector3[] tangents = [.. melding.Offsets];
            SpawnMelding(melding.PerimeterSet, new ActiveDataStruct()
            {
                TimestampMicro = melding.TimestampMicro,
                DurationMicro = melding.DurationMicro,
                Unk3 = melding.Unk3,
                FromPoints = points,
                FromTangents = tangents,
                ToPoints = points,
                ToTangets = tangents,
            });
        }

        foreach (var outpost in content.Outposts)
        {
            SpawnOutpost(outpost.ToRecord(zoneId));
        }

        // Testing
        TempSpawnTestEntities();
    }

    /// <summary>
    ///     Applies a reload of the zone's content. Deployables are respawned right away, outposts, meldings and encounters
    ///     only log, they need a restart, and the regions are the population director's. Before the zone entities spawned
    ///     there's nothing to do, the spawn reads the reloaded content.
    /// </summary>
    public void ApplyContentChanges(ZoneContent before, ZoneContent after)
    {
        if (!_hasSpawnedZoneEntities)
        {
            return;
        }

        var deployables = ContentChanges<ZoneDeployable>.Between(before.Deployables, after.Deployables);
        foreach (var gone in deployables.Removed.Concat(deployables.Changed.Select(c => c.Before)))
        {
            _lairsGoneSince.Remove(gone.Id);
            if (_contentDeployables.Remove(gone.Id, out var entity))
            {
                // Remove doesn't take a deployable's turret along
                if (entity.Turret != null)
                {
                    Remove(entity.Turret);
                }

                Remove(entity);
            }
        }

        foreach (var placed in deployables.Added.Concat(deployables.Changed.Select(c => c.After)))
        {
            SpawnContentDeployable(placed);
        }

        if (!deployables.IsEmpty)
        {
            _logger.Information(
                "Deployables of zone {ZoneId}: {Added} added, {Removed} removed, {Changed} changed",
                _shard.ZoneId,
                deployables.Added.Count,
                deployables.Removed.Count,
                deployables.Changed.Count);
        }

        if (!ContentChanges<ZoneOutpost>.Between(before.Outposts, after.Outposts).IsEmpty
            || !ContentChanges<ZoneMelding>.Between(before.Meldings, after.Meldings).IsEmpty
            || !ContentChanges<ZoneEncounter>.Between(before.Encounters, after.Encounters).IsEmpty)
        {
            _logger.Warning("Outposts, meldings or encounters of zone {ZoneId} changed, they apply after a restart", _shard.ZoneId);
        }
    }

    public void SetRemainingLifetime(IEntity entity, uint timeMs)
    {
        var tracker = _lifetimeByEntity.TryGetValue(entity.EntityId, out var value) ? value : new Lifetime();

        tracker.ExpireAt = _shard.CurrentTimeLong + timeMs;
        _lifetimeByEntity[entity.EntityId] = tracker;
    }

    public void Tick(double deltaTime, ulong currentTime, CancellationToken ct)
    {
        // Spawn entities on first real tick
        if (!_hasSpawnedZoneEntities && currentTime != 0)
        {
            _hasSpawnedZoneEntities = true;

            if (_shard.Settings.LoadZoneEntities)
            {
                SpawnZoneEntities(_shard.ZoneId);
            }
        }

        // The limit is per player, a shard wide one would keep a crowd waiting for minutes after a join
        if (!_queuedScopeIn.IsEmpty && currentTime > _lastScopeIn + _scopeInIntervalMs)
        {
            _scopeInsThisInterval.Clear();

            for (var pending = _queuedScopeIn.Count; pending > 0 && _queuedScopeIn.TryDequeue(out ScopeInRequest request); pending--)
            {
                // The scope check queues pairs again every 5 s while they still wait
                if (_scopedPlayersByEntity.TryGetValue(request.Entity.EntityId, out var scopedPlayers) && scopedPlayers.Contains(request.Player))
                {
                    continue;
                }

                _scopeInsThisInterval.TryGetValue(request.Player, out var sent);
                if (sent >= _scopeInsPerInterval)
                {
                    _queuedScopeIn.Enqueue(request);
                    continue;
                }

                ScopeIn(request.Player, request.Entity);
                _scopeInsThisInterval[request.Player] = sent + 1;
            }

            _lastScopeIn = currentTime;
        }

        // Flush changes periodically
        if (currentTime > _lastUpdateFlush + _updateFlushIntervalMs)
        {
            _lastUpdateFlush = currentTime;
            foreach (var entity in _shard.Entities.Values)
            {
                FlushChanges(entity);
            }
        }

        if (currentTime > _lastViewChecksums + _viewChecksumIntervalMs)
        {
            _lastViewChecksums = currentTime;
            SendViewChecksums();
        }

        // Check if any entities have ran out lifetime
        if (currentTime > _lastLifetimeCheck + _lifetimeCheckIntervalMs)
        {
            _lastLifetimeCheck = currentTime;
            foreach ((ulong entityId, Lifetime tracker) in _lifetimeByEntity)
            {
                if (currentTime > tracker.ExpireAt)
                {
                    Remove(entityId);
                }
            }

            RespawnLairs(currentTime);
        }

        // Check if we should scope in/out entities for each player
        if (currentTime > _lastScopeCheck + _scopeCheckIntervalMs)
        {
            _lastScopeCheck = currentTime;
            var players = _shard.Clients.Values.Where((client) => client.CanReceiveGSS);
            var entities = _shard.Entities.Values;

            foreach (var entity in entities)
            {
                if (!_scopedPlayersByEntity.TryGetValue(entity.EntityId, out var currentlyScoped))
                {
                    continue;
                }

                foreach (var player in players)
                {
                    bool isScoped = currentlyScoped.Contains(player);
                    bool shouldBeScoped = ShouldBeScoped(player, entity);
                    if (isScoped != shouldBeScoped)
                    {
                        if (shouldBeScoped)
                        {
                            _queuedScopeIn.Enqueue(new ScopeInRequest { Player = player, Entity = entity });
                        }
                        else
                        {
                            ScopeOut(player, entity);
                        }
                    }
                }
            }
        }
    }

    public void Add(ulong guid, IEntity entity)
    {
        _ = _scopedPlayersByEntity.TryAdd(guid, []);
        _shard.Entities.Add(guid, entity);
        OnAddedEntity(entity);
    }

    public void Add(IEntity entity)
    {
        var guid = new FauFau.Util.EntityGuid(_serverId, _shard.CurrentTime, _counter++, (byte)AeroMessages.Common.Controller.Character);
        _ = _scopedPlayersByEntity.TryAdd(guid.Full, []);
        _shard.Entities.Add(guid.Full, entity);
        OnAddedEntity(entity);
    }

    public void Remove(IEntity entity)
    {
        Remove(entity.EntityId);
    }

    public void Remove(FauFau.Util.EntityGuid guid)
    {
        Remove(guid.Full);
    }

    public void Remove(ulong guid)
    {
        _shard.Entities.TryGetValue(guid, out IEntity entity);
        if (entity != null)
        {
            if (entity is DeployableEntity deployable)
            {
                DetachNpcGunner(deployable);
                EjectTurretPlayer(deployable.Turret);
            }
            else if (entity is TurretEntity turret)
            {
                EjectTurretPlayer(turret);
            }

            if (entity is TinyObjectEntity { Container: CharacterEntity { Character_TinyObjectView: { } tinyView } } tinyObject)
            {
                tinyView.GetType().GetProperty($"TinyObjects_{tinyObject.ContainerIndex}Prop")?.SetValue(tinyView, null);
            }

            if (entity is CharacterEntity characterEntity)
            {
                _shard.CharacterLifecycle.OnCharacterRemoved(characterEntity);
                _shard.Duels.OnCharacterRemoved(characterEntity);
                if (characterEntity.IsNpc)
                {
                    _shard.Physics.UnregisterNpcEntity(characterEntity.EntityId);
                }
            }

            _shard.Physics.RemoveEntity(entity);

            OnRemovedEntity(entity);
            _shard.Abilities.ClearAbilityTriggers(guid);
            _shard.Entities.Remove(guid);
            _ = _scopedPlayersByEntity.TryRemove(guid, out _);
            _ = _lifetimeByEntity.TryRemove(guid, out _);
        }
    }

    /// <summary>
    ///     Despawns the hidden NPC gunner bound to a deployable's turret (status effect 1368). The gunner only exists
    ///     to drive that turret, so it must not outlive it as an invisible orphan.
    /// </summary>
    /// <param name="deployable">The deployable whose turret's hidden NPC gunner is despawned.</param>
    public void DetachNpcGunner(DeployableEntity deployable)
    {
        if (deployable?.Turret?.NpcGunner is not { } gunner)
        {
            return;
        }

        _shard.Abilities.DoRemoveEffect(gunner, TurretEntity.TurretControlEffectId, _shard.CurrentTime);
        Remove(gunner.EntityId);
    }

    public void EjectTurretPlayer(TurretEntity turret)
    {
        if (turret?.ControllingPlayer is not { CharacterEntity: { } gunner } player)
        {
            return;
        }

        turret.SetControllingPlayer(null);
        if (gunner.TurretControlledBy == turret)
        {
            gunner.TurretControlledBy = null;
        }

        if (gunner.AttachedToEntity == turret)
        {
            gunner.ClearAttachedTo();
            player.NetChannels[ChannelType.ReliableGss].SendMessage(new ExitingAttachment { ExitPosition = new Vector3(-0.5f, -0.5f, -0.47f) }, gunner.EntityId);
        }
    }

    public void KeyframeRequest(INetworkClient client, IPlayer player, ulong entityId, byte typecode, uint clientChecksum, ushort clientRefId)
    {
        WireIds.ResolveGssRoute(client.AssignedShard.Settings.GssProtocolVersion, typecode, out var ns, out var ordinal);

        // The scope out answers it, a keyframe would bring the view back
        if (client.NetChannels[ChannelType.ReliableGss].IsScopingOut(entityId, typecode))
        {
            return;
        }

        _shard.Entities.TryGetValue(entityId, out IEntity entity);
        if (entity == null)
        {
           _logger.Warning("KeyframeRequest failed to find {Entity} (tc-{TypeCode})", entityId, typecode);

           // Directly send view scope out using the received wire typecode. This fails for controllers.
           client.NetChannels[ChannelType.ReliableGss].SendScopeOut(entityId, typecode);
           return;
        }

        switch (entity)
        {
            case CharacterEntity character:
                bool isCharacterController = character.IsPlayerControlled && character.Player == player;
                if (ns != GssTables.Ns.Character)
                {
                    _logger.Warning("Unhandled KeyframeRequest for {TypeCode} (ns-{Ns} view-{ViewOrdinal})", typecode, ns, ordinal);
                    break;
                }

                if (isCharacterController && IsCharacterView((GssCharacterView)ordinal))
                {
                    player.OwnCharacterViewsRequested = true;
                }

                switch ((GssCharacterView)ordinal)
                {
                    case GssCharacterView.BaseController:
                        if (isCharacterController && character.Character_BaseController != null)
                        {
                            uint ourChecksum = character.Character_BaseController.SerializeToChecksum();
                            if (clientChecksum == ourChecksum)
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendChecksum(entity.EntityId, typecode, clientChecksum);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendControllerKeyframe(character.Character_BaseController, entity.EntityId, player.PlayerId);
                            }
                        }

                        break;
                    case GssCharacterView.MissionAndMarkerController:
                        if (isCharacterController && character.Character_MissionAndMarkerController != null)
                        {
                            uint ourChecksum = character.Character_MissionAndMarkerController.SerializeToChecksum();
                            if (clientChecksum == ourChecksum)
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendChecksum(entity.EntityId, typecode, clientChecksum);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendControllerKeyframe(character.Character_MissionAndMarkerController, entity.EntityId, player.PlayerId);
                            }
                        }

                        break;
                    case GssCharacterView.CombatController:
                        if (isCharacterController && character.Character_CombatController != null)
                        {
                            uint ourChecksum = character.Character_CombatController.SerializeToChecksum();
                            if (clientChecksum == ourChecksum)
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendChecksum(entity.EntityId, typecode, clientChecksum);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendControllerKeyframe(character.Character_CombatController, entity.EntityId, player.PlayerId);
                            }
                        }

                        break;
                    case GssCharacterView.LocalEffectsController:
                        if (isCharacterController && character.Character_LocalEffectsController != null)
                        {
                            uint ourChecksum = character.Character_LocalEffectsController.SerializeToChecksum();
                            if (clientChecksum == ourChecksum)
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendChecksum(entity.EntityId, typecode, clientChecksum);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendControllerKeyframe(character.Character_LocalEffectsController, entity.EntityId, player.PlayerId);
                            }
                        }

                        break;
                    case GssCharacterView.SpectatorController:
                        if (isCharacterController && character.Character_SpectatorController != null)
                        {
                            uint ourChecksum = character.Character_SpectatorController.SerializeToChecksum();
                            if (clientChecksum == ourChecksum)
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendChecksum(entity.EntityId, typecode, clientChecksum);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendControllerKeyframe(character.Character_SpectatorController, entity.EntityId, player.PlayerId);
                            }
                        }

                        break;
                    case GssCharacterView.ObserverView:
                        if (character.Character_ObserverView != null)
                        {
                            uint ourChecksum = character.Character_ObserverView.SerializeToChecksum();
                            if (clientChecksum == ourChecksum && client.Views.TryGetRefId(entity.EntityId, typecode, out _))
                            {
                                SendViewChecksum(client, entity.EntityId, typecode, clientChecksum, clientRefId);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(character.Character_ObserverView, entity.EntityId);
                            }
                        }

                        break;
                    case GssCharacterView.EquipmentView:
                        if (character.Character_EquipmentView != null)
                        {
                            uint ourChecksum = character.Character_EquipmentView.SerializeToChecksum();
                            if (clientChecksum == ourChecksum && client.Views.TryGetRefId(entity.EntityId, typecode, out _))
                            {
                                SendViewChecksum(client, entity.EntityId, typecode, clientChecksum, clientRefId);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(character.Character_EquipmentView, entity.EntityId);
                            }
                        }

                        break;
                    case GssCharacterView.CombatView:
                        if (character.Character_CombatView != null)
                        {
                            uint ourChecksum = character.Character_CombatView.SerializeToChecksum();
                            if (clientChecksum == ourChecksum && client.Views.TryGetRefId(entity.EntityId, typecode, out _))
                            {
                                SendViewChecksum(client, entity.EntityId, typecode, clientChecksum, clientRefId);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(character.Character_CombatView, entity.EntityId);
                            }
                        }

                        break;
                    case GssCharacterView.MovementView:
                        if (character.Character_MovementView != null)
                        {
                            uint ourChecksum = character.Character_MovementView.SerializeToChecksum();
                            if (clientChecksum == ourChecksum && client.Views.TryGetRefId(entity.EntityId, typecode, out _))
                            {
                                SendViewChecksum(client, entity.EntityId, typecode, clientChecksum, clientRefId);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(character.Character_MovementView, entity.EntityId);
                            }
                        }

                        break;
                    case GssCharacterView.TinyObjectView:
                        if (character.Character_TinyObjectView != null)
                        {
                            uint ourChecksum = character.Character_TinyObjectView.SerializeToChecksum();
                            if (clientChecksum == ourChecksum && client.Views.TryGetRefId(entity.EntityId, typecode, out _))
                            {
                                SendViewChecksum(client, entity.EntityId, typecode, clientChecksum, clientRefId);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(character.Character_TinyObjectView, entity.EntityId);
                            }
                        }

                        break;
                    default:
                        _logger.Warning("Unhandled KeyframeRequest for {TypeCode} (ns-{Ns} view-{ViewOrdinal})", typecode, ns, ordinal);
                        break;
                }

                break;

            case MeldingEntity melding:
                if (ns != GssTables.Ns.Melding)
                {
                    _logger.Warning("Unhandled KeyframeRequest for {TypeCode} (ns-{Ns} view-{ViewOrdinal})", typecode, ns, ordinal);
                    break;
                }

                switch ((GssMeldingView)ordinal)
                {
                    case GssMeldingView.ObserverView:
                        if (melding.Melding_ObserverView != null)
                        {
                            uint ourChecksum = melding.Melding_ObserverView.SerializeToChecksum();
                            if (clientChecksum == ourChecksum && client.Views.TryGetRefId(entity.EntityId, typecode, out _))
                            {
                                SendViewChecksum(client, entity.EntityId, typecode, clientChecksum, clientRefId);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(melding.Melding_ObserverView, entity.EntityId);
                            }
                        }

                        break;
                    default:
                        _logger.Warning("Unhandled KeyframeRequest for {TypeCode} (ns-{Ns} view-{ViewOrdinal})", typecode, ns, ordinal);
                        break;
                }

                break;

            case MeldingBubbleEntity meldingBubble:
                if (ns != GssTables.Ns.MeldingBubble)
                {
                    _logger.Warning("Unhandled KeyframeRequest for {TypeCode} (ns-{Ns} view-{ViewOrdinal})", typecode, ns, ordinal);
                    break;
                }

                switch ((GssMeldingBubbleView)ordinal)
                {
                    case GssMeldingBubbleView.ObserverView:
                        if (meldingBubble.MeldingBubble_ObserverView != null)
                        {
                            uint ourChecksum = meldingBubble.MeldingBubble_ObserverView.SerializeToChecksum();
                            if (clientChecksum == ourChecksum && client.Views.TryGetRefId(entity.EntityId, typecode, out _))
                            {
                                SendViewChecksum(client, entity.EntityId, typecode, clientChecksum, clientRefId);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(meldingBubble.MeldingBubble_ObserverView, entity.EntityId);
                            }
                        }

                        break;
                    default:
                        _logger.Warning("Unhandled KeyframeRequest for {TypeCode} (ns-{Ns} view-{ViewOrdinal})", typecode, ns, ordinal);
                        break;
                }

                break;

            case AreaVisualDataEntity areaVisualData:
                if (ns != GssTables.Ns.AreaVisualData)
                {
                    _logger.Warning("Unhandled KeyframeRequest for {TypeCode} (ns-{Ns} view-{ViewOrdinal})", typecode, ns, ordinal);
                    break;
                }

                switch ((GssAreaVisualDataView)ordinal)
                {
                    case GssAreaVisualDataView.ObserverView:
                        if (areaVisualData.AreaVisualData_ObserverView != null)
                        {
                            uint ourChecksum = areaVisualData.AreaVisualData_ObserverView.SerializeToChecksum();
                            if (clientChecksum == ourChecksum && client.Views.TryGetRefId(entity.EntityId, typecode, out _))
                            {
                                SendViewChecksum(client, entity.EntityId, typecode, clientChecksum, clientRefId);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(areaVisualData.AreaVisualData_ObserverView, entity.EntityId);
                            }
                        }

                        break;
                    case GssAreaVisualDataView.ParticleEffectsView:
                        if (areaVisualData.AreaVisualData_ParticleEffectsView != null)
                        {
                            uint ourChecksum = areaVisualData.AreaVisualData_ParticleEffectsView.SerializeToChecksum();
                            if (clientChecksum == ourChecksum && client.Views.TryGetRefId(entity.EntityId, typecode, out _))
                            {
                                SendViewChecksum(client, entity.EntityId, typecode, clientChecksum, clientRefId);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(areaVisualData.AreaVisualData_ParticleEffectsView, entity.EntityId);
                            }
                        }

                        break;
                    case GssAreaVisualDataView.MapMarkerView:
                        if (areaVisualData.AreaVisualData_MapMarkerView != null)
                        {
                            uint ourChecksum = areaVisualData.AreaVisualData_MapMarkerView.SerializeToChecksum();
                            if (clientChecksum == ourChecksum && client.Views.TryGetRefId(entity.EntityId, typecode, out _))
                            {
                                SendViewChecksum(client, entity.EntityId, typecode, clientChecksum, clientRefId);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(areaVisualData.AreaVisualData_MapMarkerView, entity.EntityId);
                            }
                        }

                        break;
                    case GssAreaVisualDataView.TinyObjectView:
                        if (areaVisualData.AreaVisualData_TinyObjectView != null)
                        {
                            uint ourChecksum = areaVisualData.AreaVisualData_TinyObjectView.SerializeToChecksum();
                            if (clientChecksum == ourChecksum && client.Views.TryGetRefId(entity.EntityId, typecode, out _))
                            {
                                SendViewChecksum(client, entity.EntityId, typecode, clientChecksum, clientRefId);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(areaVisualData.AreaVisualData_TinyObjectView, entity.EntityId);
                            }
                        }

                        break;
                    case GssAreaVisualDataView.LootObjectView:
                        if (areaVisualData.AreaVisualData_LootObjectView != null)
                        {
                            uint ourChecksum = areaVisualData.AreaVisualData_LootObjectView.SerializeToChecksum();
                            if (clientChecksum == ourChecksum && client.Views.TryGetRefId(entity.EntityId, typecode, out _))
                            {
                                SendViewChecksum(client, entity.EntityId, typecode, clientChecksum, clientRefId);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(areaVisualData.AreaVisualData_LootObjectView, entity.EntityId);
                            }
                        }

                        break;
                    case GssAreaVisualDataView.ForceShieldView:
                        if (areaVisualData.AreaVisualData_ForceShieldView != null)
                        {
                            uint ourChecksum = areaVisualData.AreaVisualData_ForceShieldView.SerializeToChecksum();
                            if (clientChecksum == ourChecksum && client.Views.TryGetRefId(entity.EntityId, typecode, out _))
                            {
                                SendViewChecksum(client, entity.EntityId, typecode, clientChecksum, clientRefId);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(areaVisualData.AreaVisualData_ForceShieldView, entity.EntityId);
                            }
                        }

                        break;
                    default:
                        _logger.Warning("Unhandled KeyframeRequest for {TypeCode} (ns-{Ns} view-{ViewOrdinal})", typecode, ns, ordinal);
                        break;
                }

                break;

            case VehicleEntity vehicle:
                bool isVehicleController = vehicle.IsPlayerControlled && vehicle.ControllingPlayer == player;
                if (ns != GssTables.Ns.Vehicle)
                {
                    _logger.Warning("Unhandled KeyframeRequest for {TypeCode} (ns-{Ns} view-{ViewOrdinal})", typecode, ns, ordinal);
                    break;
                }

                switch ((GssVehicleView)ordinal)
                {
                    case GssVehicleView.BaseController:
                        if (isVehicleController && vehicle.Vehicle_BaseController != null)
                        {
                            uint ourChecksum = vehicle.Vehicle_BaseController.SerializeToChecksum();
                            if (clientChecksum == ourChecksum)
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendChecksum(entity.EntityId, typecode, clientChecksum);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendControllerKeyframe(vehicle.Vehicle_BaseController, entity.EntityId, player.PlayerId);
                            }
                        }

                        break;
                    case GssVehicleView.CombatController:
                        if (isVehicleController && vehicle.Vehicle_CombatController != null)
                        {
                            uint ourChecksum = vehicle.Vehicle_CombatController.SerializeToChecksum();
                            if (clientChecksum == ourChecksum)
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendChecksum(entity.EntityId, typecode, clientChecksum);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendControllerKeyframe(vehicle.Vehicle_CombatController, entity.EntityId, player.PlayerId);
                            }
                        }

                        break;
                    case GssVehicleView.ObserverView:
                        if (vehicle.Vehicle_ObserverView != null)
                        {
                            uint ourChecksum = vehicle.Vehicle_ObserverView.SerializeToChecksum();
                            if (clientChecksum == ourChecksum && client.Views.TryGetRefId(entity.EntityId, typecode, out _))
                            {
                                SendViewChecksum(client, entity.EntityId, typecode, clientChecksum, clientRefId);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(vehicle.Vehicle_ObserverView, entity.EntityId);
                            }
                        }

                        break;
                    case GssVehicleView.CombatView:
                        if (vehicle.Vehicle_CombatView != null)
                        {
                            uint ourChecksum = vehicle.Vehicle_CombatView.SerializeToChecksum();
                            if (clientChecksum == ourChecksum && client.Views.TryGetRefId(entity.EntityId, typecode, out _))
                            {
                                SendViewChecksum(client, entity.EntityId, typecode, clientChecksum, clientRefId);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(vehicle.Vehicle_CombatView, entity.EntityId);
                            }
                        }

                        break;
                    case GssVehicleView.MovementView:
                        if (vehicle.Vehicle_MovementView != null)
                        {
                            uint ourChecksum = vehicle.Vehicle_MovementView.SerializeToChecksum();
                            if (clientChecksum == ourChecksum && client.Views.TryGetRefId(entity.EntityId, typecode, out _))
                            {
                                SendViewChecksum(client, entity.EntityId, typecode, clientChecksum, clientRefId);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(vehicle.Vehicle_MovementView, entity.EntityId);
                            }
                        }

                        break;
                    default:
                        _logger.Warning("Unhandled KeyframeRequest for {TypeCode} (ns-{Ns} view-{ViewOrdinal})", typecode, ns, ordinal);
                        break;
                }

                break;

            case DeployableEntity deployable:
                if (ns != GssTables.Ns.Deployable)
                {
                    _logger.Warning("Unhandled KeyframeRequest for {TypeCode} (ns-{Ns} view-{ViewOrdinal})", typecode, ns, ordinal);
                    break;
                }

                switch ((GssDeployableView)ordinal)
                {
                    // TODO: GssDeployableView.HardpointView
                    case GssDeployableView.ObserverView:
                        if (deployable.Deployable_ObserverView != null)
                        {
                            uint ourChecksum = deployable.Deployable_ObserverView.SerializeToChecksum();
                            if (clientChecksum == ourChecksum && client.Views.TryGetRefId(entity.EntityId, typecode, out _))
                            {
                                SendViewChecksum(client, entity.EntityId, typecode, clientChecksum, clientRefId);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(deployable.Deployable_ObserverView, entity.EntityId);
                            }
                        }

                        break;
                    default:
                        _logger.Warning("Unhandled KeyframeRequest for {TypeCode} (ns-{Ns} view-{ViewOrdinal})", typecode, ns, ordinal);
                        break;
                }

                break;

            case TurretEntity turret:
                bool isTurretController = turret.IsPlayerControlled && turret.ControllingPlayer == player;
                if (ns != GssTables.Ns.Turret)
                {
                    _logger.Warning("Unhandled KeyframeRequest for {TypeCode} (ns-{Ns} view-{ViewOrdinal})", typecode, ns, ordinal);
                    break;
                }

                switch ((GssTurretView)ordinal)
                {
                    case GssTurretView.BaseController:
                        if (isTurretController && turret.Turret_BaseController != null)
                        {
                            uint ourChecksum = turret.Turret_BaseController.SerializeToChecksum();
                            if (clientChecksum == ourChecksum)
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendChecksum(entity.EntityId, typecode, clientChecksum);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendControllerKeyframe(turret.Turret_BaseController, entity.EntityId, player.PlayerId);
                            }
                        }

                        break;
                    case GssTurretView.ObserverView:
                        if (turret.Turret_ObserverView != null)
                        {
                            uint ourChecksum = turret.Turret_ObserverView.SerializeToChecksum();
                            if (clientChecksum == ourChecksum && client.Views.TryGetRefId(entity.EntityId, typecode, out _))
                            {
                                SendViewChecksum(client, entity.EntityId, typecode, clientChecksum, clientRefId);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(turret.Turret_ObserverView, entity.EntityId);
                            }
                        }

                        break;
                    default:
                        _logger.Warning("Unhandled KeyframeRequest for {TypeCode} (ns-{Ns} view-{ViewOrdinal})", typecode, ns, ordinal);
                        break;
                }

                break;

            case OutpostEntity outpost:
                if (ns != GssTables.Ns.Outpost)
                {
                    _logger.Warning("Unhandled KeyframeRequest for {TypeCode} (ns-{Ns} view-{ViewOrdinal})", typecode, ns, ordinal);
                    break;
                }

                switch ((GssOutpostView)ordinal)
                {
                    case GssOutpostView.ObserverView:
                        if (outpost.Outpost_ObserverView != null)
                        {
                            uint ourChecksum = outpost.Outpost_ObserverView.SerializeToChecksum();
                            if (clientChecksum == ourChecksum && client.Views.TryGetRefId(entity.EntityId, typecode, out _))
                            {
                                SendViewChecksum(client, entity.EntityId, typecode, clientChecksum, clientRefId);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(outpost.Outpost_ObserverView, entity.EntityId);
                            }
                        }

                        break;
                    default:
                        _logger.Warning("Unhandled KeyframeRequest for {TypeCode} (ns-{Ns} view-{ViewOrdinal})", typecode, ns, ordinal);
                        break;
                }

                break;

            case ThumperEntity thumper:
                if (ns != GssTables.Ns.ResourceNode)
                {
                    _logger.Warning("Unhandled KeyframeRequest for {TypeCode} (ns-{Ns} view-{ViewOrdinal})", typecode, ns, ordinal);
                    break;
                }

                switch ((GssResourceNodeView)ordinal)
                {
                    case GssResourceNodeView.ObserverView:
                        if (thumper.ResourceNode_ObserverView != null)
                        {
                            uint ourChecksum = thumper.ResourceNode_ObserverView.SerializeToChecksum();
                            if (clientChecksum == ourChecksum && client.Views.TryGetRefId(entity.EntityId, typecode, out _))
                            {
                                SendViewChecksum(client, entity.EntityId, typecode, clientChecksum, clientRefId);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(thumper.ResourceNode_ObserverView, entity.EntityId);
                            }
                        }

                        break;
                    default:
                        _logger.Warning("Unhandled KeyframeRequest for {TypeCode} (ns-{Ns} view-{ViewOrdinal})", typecode, ns, ordinal);
                        break;
                }

                break;

            case CarryableEntity carryable:
                if (ns != GssTables.Ns.CarryableObject)
                {
                    _logger.Warning("Unhandled KeyframeRequest for {TypeCode} (ns-{Ns} view-{ViewOrdinal})", typecode, ns, ordinal);
                    break;
                }

                switch ((GssCarryableObjectView)ordinal)
                {
                    case GssCarryableObjectView.ObserverView:
                        if (carryable.CarryableObject_ObserverView != null)
                        {
                            uint ourChecksum = carryable.CarryableObject_ObserverView.SerializeToChecksum();
                            if (clientChecksum == ourChecksum && client.Views.TryGetRefId(entity.EntityId, typecode, out _))
                            {
                                SendViewChecksum(client, entity.EntityId, typecode, clientChecksum, clientRefId);
                            }
                            else
                            {
                                client.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(carryable.CarryableObject_ObserverView, entity.EntityId);
                            }
                        }

                        break;
                    default:
                        _logger.Warning("Unhandled KeyframeRequest for {TypeCode} (ns-{Ns} view-{ViewOrdinal})", typecode, ns, ordinal);
                        break;
                }

                break;

            default:
                _logger.Warning("Unhandled KeyframeRequest for {TypeCode} (ns-{Ns} view-{ViewOrdinal})", typecode, ns, ordinal);
                break;
        }
    }

    public void QueueScopeIn(INetworkPlayer player, IEntity entity)
    {
        _queuedScopeIn.Enqueue(new ScopeInRequest { Player = player, Entity = entity });
    }

    public void ScopeIn(INetworkPlayer player, IEntity entity)
    {
        // Avoid sending messages if player is not in the appropriate state
        if (!player.CanReceiveGSS)
        {
            return;
        }

        // The entity can die or despawn while its scope-in request waits in
        // the queue. NPCs that die in combat make this frequent. A direct
        // index then stops the server with a KeyNotFoundException.
        if (!_scopedPlayersByEntity.TryGetValue(entity.EntityId, out var scopedPlayers))
        {
            return;
        }

        scopedPlayers.Add(player);

        if (entity is CharacterEntity character)
        {
            bool isOwnCharacter = character.IsPlayerControlled && character.Player == player;

            if (isOwnCharacter)
            {
                var baseController = character.Character_BaseController;
                var combatController = character.Character_CombatController;
                var missionController = character.Character_MissionAndMarkerController;
                var effectsController = character.Character_LocalEffectsController;
                var specController = character.Character_SpectatorController;

                bool haveBaseController = baseController != null;
                bool haveCombatController = combatController != null;
                bool haveMissionController = missionController != null;
                bool haveEffectsController = effectsController != null;
                bool haveSpecController = specController != null;

                if (haveBaseController && haveCombatController && haveMissionController && haveEffectsController)
                {
                    var chassisId = character.CurrentLoadout.ChassisID;
                    var progression = player.Battleframes.Get(chassisId);

                    player.NetChannels[ChannelType.ReliableGss].SendControllerKeyframe(baseController, entity.EntityId, player.PlayerId);
                    player.NetChannels[ChannelType.ReliableGss].SendControllerKeyframe(combatController, entity.EntityId, player.PlayerId);
                    player.NetChannels[ChannelType.ReliableGss].SendControllerKeyframe(effectsController, entity.EntityId, player.PlayerId);
                    player.NetChannels[ChannelType.ReliableGss].SendControllerKeyframe(missionController, entity.EntityId, player.PlayerId);
                    _shard.Progression.Elite.SendInitAll(player, chassisId);
                    player.NetChannels[ChannelType.ReliableGss].SendMessage(new CharacterLoaded(), entity.EntityId);
                    _shard.Progression.SendXpRefresh(player, chassisId);

                    player.Inventory.SendFullInventory();
                    player.Inventory.EnablePartialUpdates = true;
                    player.Unlocks.SendFullUnlocks();
                }
            }

            // The client requests its own views when ready
            if (!isOwnCharacter)
            {
                var observer = character.Character_ObserverView;
                var equipment = character.Character_EquipmentView;
                var combat = character.Character_CombatView;
                var movement = character.Character_MovementView;
                var tinyobject = character.Character_TinyObjectView;

                bool haveObserver = observer != null;
                bool haveEquipment = equipment != null;
                bool haveCombat = combat != null;
                bool haveMovement = movement != null;
                bool haveTinyObject = tinyobject != null;

                if (haveObserver && haveEquipment && haveCombat && haveMovement)
                {
                    player.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(observer, entity.EntityId);
                    player.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(equipment, entity.EntityId);
                    player.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(combat, entity.EntityId);
                    player.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(movement, entity.EntityId);
                }

                if (haveTinyObject)
                {
                    player.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(tinyobject, entity.EntityId);
                }
            }
        }
        else if (entity is MeldingEntity melding)
        {
            var observer = melding.Melding_ObserverView;
            bool haveObserver = observer != null;
            if (haveObserver)
            {
                 player.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(observer, entity.EntityId);
            }
        }
        else if (entity is MeldingBubbleEntity meldingBubble)
        {
            var observer = meldingBubble.MeldingBubble_ObserverView;
            bool haveObserver = observer != null;
            if (haveObserver)
            {
                 player.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(observer, entity.EntityId);
            }
        }
        else if (entity is VehicleEntity vehicle)
        {
            if (vehicle.IsPlayerControlled && vehicle.ControllingPlayer == player)
            {
                var baseController = vehicle.Vehicle_BaseController;
                var combatController = vehicle.Vehicle_CombatController;

                bool haveBaseController = baseController != null;
                bool haveCombatController = combatController != null;

                if (haveBaseController && haveCombatController)
                {
                    player.NetChannels[ChannelType.ReliableGss].SendControllerKeyframe(baseController, entity.EntityId, player.PlayerId);
                    player.NetChannels[ChannelType.ReliableGss].SendControllerKeyframe(combatController, entity.EntityId, player.PlayerId);
                }
            }

            var observer = vehicle.Vehicle_ObserverView;
            var combat = vehicle.Vehicle_CombatView;
            var movement = vehicle.Vehicle_MovementView;

            bool haveObserver = observer != null;
            bool haveCombat = combat != null;
            bool haveMovement = movement != null;

            if (haveObserver && haveCombat && haveMovement)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(observer, entity.EntityId);
                player.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(combat, entity.EntityId);
                player.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(movement, entity.EntityId);
            }
        }
        else if (entity is DeployableEntity deployable)
        {
            var observer = deployable.Deployable_ObserverView;
            bool haveObserver = observer != null;
            if (haveObserver)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(observer, entity.EntityId);
            }
        }
        else if (entity is TurretEntity turret)
        {
            if (turret.IsPlayerControlled && turret.ControllingPlayer == player)
            {
                var baseController = turret.Turret_BaseController;

                bool haveBaseController = baseController != null;

                if (haveBaseController)
                {
                    player.NetChannels[ChannelType.ReliableGss].SendControllerKeyframe(baseController, entity.EntityId, player.PlayerId);
                }
            }

            var observer = turret.Turret_ObserverView;

            bool haveObserver = observer != null;

            if (haveObserver)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(observer, entity.EntityId);
            }
        }
        else if (entity is OutpostEntity outpost)
        {
            var observer = outpost.Outpost_ObserverView;
            bool haveObserver = observer != null;
            if (haveObserver)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(observer, entity.EntityId);
            }
        }
        else if (entity is ThumperEntity thumper)
        {
            var observer = thumper.ResourceNode_ObserverView;
            bool haveObserver = observer != null;
            if (haveObserver)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(observer, entity.EntityId);
            }
        }
        else if (entity is CarryableEntity carryable)
        {
            var observer = carryable.CarryableObject_ObserverView;
            bool haveObserver = observer != null;
            if (haveObserver)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(observer, entity.EntityId);
            }
        }
        else if (entity is AreaVisualDataEntity avd)
        {
            var observer = avd.AreaVisualData_ObserverView;
            if (observer != null)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(observer, entity.EntityId);
            }

            var particleEffects = avd.AreaVisualData_ParticleEffectsView;
            if (particleEffects != null)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(particleEffects, entity.EntityId);
            }

            var mapMarker = avd.AreaVisualData_MapMarkerView;
            if (mapMarker != null)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(mapMarker, entity.EntityId);
            }

            var tinyObject = avd.AreaVisualData_TinyObjectView;
            if (tinyObject != null)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(tinyObject, entity.EntityId);
            }

            var lootObject = avd.AreaVisualData_LootObjectView;
            if (lootObject != null)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(lootObject, entity.EntityId);
            }

            var forceShield = avd.AreaVisualData_ForceShieldView;
            if (forceShield != null)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewKeyframe(forceShield, entity.EntityId);
            }
        }
    }

    public void ScopeOut(INetworkPlayer player, IEntity entity)
    {
        if (_scopedPlayersByEntity.TryGetValue(entity.EntityId, out var scopedPlayers))
        {
            scopedPlayers.Remove(player);
        }

        // Avoid sending messages if player is not in the appropriate state
        if (!player.CanReceiveGSS)
        {
            return;
        }

        if (entity is CharacterEntity character)
        {
            if (character.IsPlayerControlled && character.Player == player)
            {
                var baseController = character.Character_BaseController;
                var combatController = character.Character_CombatController;
                var missionController = character.Character_MissionAndMarkerController;
                var effectsController = character.Character_LocalEffectsController;
                var specController = character.Character_SpectatorController;

                bool haveBaseController = baseController != null;
                bool haveCombatController = combatController != null;
                bool haveMissionController = missionController != null;
                bool haveEffectsController = effectsController != null;
                bool haveSpecController = specController != null;

                if (haveBaseController)
                {
                    player.NetChannels[ChannelType.ReliableGss].SendControllerRemove(baseController, entity.EntityId, player.PlayerId);
                }

                if (haveCombatController)
                {
                    player.NetChannels[ChannelType.ReliableGss].SendControllerRemove(combatController, entity.EntityId, player.PlayerId);
                }

                if (haveMissionController)
                {
                    player.NetChannels[ChannelType.ReliableGss].SendControllerRemove(missionController, entity.EntityId, player.PlayerId);
                }

                if (haveEffectsController)
                {
                    player.NetChannels[ChannelType.ReliableGss].SendControllerRemove(effectsController, entity.EntityId, player.PlayerId);
                }

                if (haveSpecController)
                {
                    player.NetChannels[ChannelType.ReliableGss].SendControllerRemove(specController, entity.EntityId, player.PlayerId);
                }
            }

            var observer = character.Character_ObserverView;
            var equipment = character.Character_EquipmentView;
            var combat = character.Character_CombatView;
            var movement = character.Character_MovementView;
            var tinyobject = character.Character_TinyObjectView;

            bool haveObserver = observer != null;
            bool haveEquipment = equipment != null;
            bool haveCombat = combat != null;
            bool haveMovement = movement != null;
            bool haveTinyObject = tinyobject != null;

            if (haveObserver)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewScopeOut(observer, entity.EntityId);
            }

            if (haveEquipment)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewScopeOut(equipment, entity.EntityId);
            }

            if (haveCombat)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewScopeOut(combat, entity.EntityId);
            }

            if (haveMovement)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewScopeOut(movement, entity.EntityId);
            }

            if (haveTinyObject)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewScopeOut(tinyobject, entity.EntityId);
            }
        }
        else if (entity is MeldingEntity melding)
        {
            var observer = melding.Melding_ObserverView;
            bool haveObserver = observer != null;
            if (haveObserver)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewScopeOut(observer, entity.EntityId);
            }
        }
        else if (entity is MeldingBubbleEntity meldingBubble)
        {
            var observer = meldingBubble.MeldingBubble_ObserverView;
            bool haveObserver = observer != null;
            if (haveObserver)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewScopeOut(observer, entity.EntityId);
            }
        }
        else if (entity is VehicleEntity vehicle)
        {
            if (vehicle.IsPlayerControlled && vehicle.ControllingPlayer == player)
            {
                var baseController = vehicle.Vehicle_BaseController;
                var combatController = vehicle.Vehicle_CombatController;

                bool haveBaseController = baseController != null;
                bool haveCombatController = combatController != null;

                if (haveBaseController)
                {
                    player.NetChannels[ChannelType.ReliableGss].SendControllerRemove(baseController, entity.EntityId, player.PlayerId);
                }

                if (haveCombatController)
                {
                    player.NetChannels[ChannelType.ReliableGss].SendControllerRemove(combatController, entity.EntityId, player.PlayerId);
                }
            }

            var observer = vehicle.Vehicle_ObserverView;
            var combat = vehicle.Vehicle_CombatView;
            var movement = vehicle.Vehicle_MovementView;

            bool haveObserver = observer != null;
            bool haveCombat = combat != null;
            bool haveMovement = movement != null;

            if (haveObserver)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewScopeOut(observer, entity.EntityId);
            }

            if (haveCombat)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewScopeOut(combat, entity.EntityId);
            }

            if (haveMovement)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewScopeOut(movement, entity.EntityId);
            }
        }
        else if (entity is DeployableEntity deployable)
        {
            var observer = deployable.Deployable_ObserverView;
            bool haveObserver = observer != null;
            if (haveObserver)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewScopeOut(observer, entity.EntityId);
            }
        }
        else if (entity is TurretEntity turret)
        {
            if (turret.IsPlayerControlled && turret.ControllingPlayer == player)
            {
                var baseController = turret.Turret_BaseController;

                bool haveBaseController = baseController != null;

                if (haveBaseController)
                {
                    player.NetChannels[ChannelType.ReliableGss].SendControllerRemove(baseController, entity.EntityId, player.PlayerId);
                }
            }

            var observer = turret.Turret_ObserverView;

            bool haveObserver = observer != null;

            if (haveObserver)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewScopeOut(observer, entity.EntityId);
            }
        }
        else if (entity is OutpostEntity outpost)
        {
            var observer = outpost.Outpost_ObserverView;
            bool haveObserver = observer != null;
            if (haveObserver)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewScopeOut(observer, entity.EntityId);
            }
        }
        else if (entity is ThumperEntity thumper)
        {
            var observer = thumper.ResourceNode_ObserverView;
            bool haveObserver = observer != null;
            if (haveObserver)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewScopeOut(observer, entity.EntityId);
            }
        }
        else if (entity is CarryableEntity carryable)
        {
            var observer = carryable.CarryableObject_ObserverView;
            bool haveObserver = observer != null;
            if (haveObserver)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewScopeOut(observer, entity.EntityId);
            }
        }
        else if (entity is AreaVisualDataEntity avd)
        {
            var observer = avd.AreaVisualData_ObserverView;
            if (observer != null)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewScopeOut(observer, entity.EntityId);
            }

            var particleEffects = avd.AreaVisualData_ParticleEffectsView;
            if (particleEffects != null)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewScopeOut(particleEffects, entity.EntityId);
            }

            var mapMarker = avd.AreaVisualData_MapMarkerView;
            if (mapMarker != null)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewScopeOut(mapMarker, entity.EntityId);
            }

            var tinyObject = avd.AreaVisualData_TinyObjectView;
            if (tinyObject != null)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewScopeOut(tinyObject, entity.EntityId);
            }

            var lootObject = avd.AreaVisualData_LootObjectView;
            if (lootObject != null)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewScopeOut(lootObject, entity.EntityId);
            }

            var forceShield = avd.AreaVisualData_ForceShieldView;
            if (forceShield != null)
            {
                player.NetChannels[ChannelType.ReliableGss].SendViewScopeOut(forceShield, entity.EntityId);
            }
        }
    }

    public void RemoveControllers(INetworkPlayer player, IEntity entity)
    {
        if (entity is VehicleEntity vehicle)
        {
            if (vehicle.IsPlayerControlled && vehicle.ControllingPlayer == player)
            {
                var baseController = vehicle.Vehicle_BaseController;
                var combatController = vehicle.Vehicle_CombatController;

                bool haveBaseController = baseController != null;
                bool haveCombatController = combatController != null;

                if (haveBaseController && haveCombatController)
                {
                    // By forcing a flush we ensure that the update to the vehicle state to remove the controlling player are sent down before we remove the controllers. Without this the order of messages won't match the capture and it doesn't behave as we want.
                    FlushViewChangesToPlayer(baseController, entity.EntityId, player);
                    FlushViewChangesToPlayer(combatController, entity.EntityId, player);
                    player.NetChannels[ChannelType.ReliableGss].SendControllerRemove(baseController, entity.EntityId, player.PlayerId);
                    player.NetChannels[ChannelType.ReliableGss].SendControllerRemove(combatController, entity.EntityId, player.PlayerId);
                }
            }
        }
        else if (entity is TurretEntity turret)
        {
            if (turret.IsPlayerControlled && turret.ControllingPlayer == player)
            {
                var baseController = turret.Turret_BaseController;

                bool haveBaseController = baseController != null;

                if (haveBaseController)
                {
                    // By forcing a flush we ensure that the update to the turret state to remove the controlling player are sent down before we remove the controllers. Without this the order of messages won't match the capture and it doesn't behave as we want.
                    FlushViewChangesToPlayer(baseController, entity.EntityId, player);
                    player.NetChannels[ChannelType.ReliableGss].SendControllerRemove(baseController, entity.EntityId, player.PlayerId);
                }
            }
        }
    }

    public void FlushChanges(IEntity entity)
    {
        if (entity is CharacterEntity character)
        {
            if (character.IsPlayerControlled)
            {
                FlushViewChangesToPlayer(character.Character_BaseController, character.EntityId, character.Player);
                FlushViewChangesToPlayer(character.Character_CombatController, character.EntityId, character.Player);
                FlushViewChangesToPlayer(character.Character_MissionAndMarkerController, character.EntityId, character.Player);
                FlushViewChangesToPlayer(character.Character_LocalEffectsController, character.EntityId, character.Player);
                FlushViewChangesToPlayer(character.Character_SpectatorController, character.EntityId, character.Player);
            }

            // Skip the owner if they have not yet received the views.
            INetworkPlayer ownViewsHoldout = character.IsPlayerControlled && character.Player != null && !character.Player.OwnCharacterViewsRequested
                                                ? character.Player
                                                : null;

            // We don't flush Character_MovementView as those changes are basically handled entirely by CurrentPoseUpdate
            FlushViewChangesToScoped(character.Character_ObserverView, character.EntityId, ownViewsHoldout);
            FlushViewChangesToScoped(character.Character_EquipmentView, character.EntityId, ownViewsHoldout);
            FlushViewChangesToScoped(character.Character_CombatView, character.EntityId, ownViewsHoldout);
            FlushViewChangesToScoped(character.Character_TinyObjectView, character.EntityId, ownViewsHoldout);
        }
        else if (entity is MeldingEntity melding)
        {
            FlushViewChangesToScoped(melding.Melding_ObserverView, melding.EntityId);
        }
        else if (entity is MeldingBubbleEntity meldingBubble)
        {
            FlushViewChangesToScoped(meldingBubble.MeldingBubble_ObserverView, meldingBubble.EntityId);
        }
        else if (entity is VehicleEntity vehicle)
        {
            if (vehicle.IsPlayerControlled)
            {
                FlushViewChangesToPlayer(vehicle.Vehicle_BaseController, vehicle.EntityId, vehicle.ControllingPlayer);
                FlushViewChangesToPlayer(vehicle.Vehicle_CombatController, vehicle.EntityId, vehicle.ControllingPlayer);
            }

            FlushViewChangesToScoped(vehicle.Vehicle_ObserverView, vehicle.EntityId);
            FlushViewChangesToScoped(vehicle.Vehicle_CombatView, vehicle.EntityId);
            FlushViewChangesToScoped(vehicle.Vehicle_MovementView, vehicle.EntityId);
        }
        else if (entity is OutpostEntity outpost)
        {
            FlushViewChangesToScoped(outpost.Outpost_ObserverView, outpost.EntityId);
        }
        else if (entity is DeployableEntity deployable)
        {
            FlushViewChangesToScoped(deployable.Deployable_ObserverView, deployable.EntityId);
        }
        else if (entity is TurretEntity turret)
        {
            if (turret.IsPlayerControlled)
            {
                FlushViewChangesToPlayer(turret.Turret_BaseController, turret.EntityId, turret.ControllingPlayer);
            }

            FlushViewChangesToScoped(turret.Turret_ObserverView, turret.EntityId);
        }
        else if (entity is ThumperEntity thumper)
        {
            FlushViewChangesToScoped(thumper.ResourceNode_ObserverView, thumper.EntityId);
        }
        else if (entity is CarryableEntity carryable)
        {
            FlushViewChangesToScoped(carryable.CarryableObject_ObserverView, carryable.EntityId);
        }
        else if (entity is AreaVisualDataEntity avd)
        {
            FlushViewChangesToScoped(avd.AreaVisualData_ObserverView, avd.EntityId);
            FlushViewChangesToScoped(avd.AreaVisualData_ParticleEffectsView, avd.EntityId);
            FlushViewChangesToScoped(avd.AreaVisualData_MapMarkerView, avd.EntityId);
            FlushViewChangesToScoped(avd.AreaVisualData_TinyObjectView, avd.EntityId);
            FlushViewChangesToScoped(avd.AreaVisualData_LootObjectView, avd.EntityId);
            FlushViewChangesToScoped(avd.AreaVisualData_ForceShieldView, avd.EntityId);
        }
    }

    public void FlushViewChangesToPlayer<TPacket>(TPacket view, ulong entityId, INetworkPlayer player)
    where TPacket : class, IAeroViewInterface
    {
        // Just to reduce repetition
        bool shouldFlush = view != null && view.GetPackedChangesSize() > 0;
        bool shouldSend = player.Status.Equals(IPlayer.PlayerStatus.Playing) || player.Status.Equals(IPlayer.PlayerStatus.Loading);
        if (shouldFlush && shouldSend)
        {
            player.NetChannels[ChannelType.ReliableGss].SendChanges(view, entityId);
        }
    }

    public void FlushViewChangesToScoped<TPacket>(TPacket view, ulong entityId, INetworkPlayer except = null)
    where TPacket : class, IAeroViewInterface
    {
        // We can only call SerializeChangesToMemory once but we need to send to multiple players.
        bool shouldFlush = view != null && view.GetPackedChangesSize() > 0;
        if (!shouldFlush)
        {
            return;
        }

        view.SerializeChangesToMemory(out var update);

        if (!_scopedPlayersByEntity.TryGetValue(entityId, out var scopedPlayers))
        {
            return;
        }

        if (!WireIds.TryGetGssWireIds(typeof(TPacket), _shard.Settings.GssProtocolVersion, out var typecode, out _))
        {
            _logger.Error("Could not resolve GSS wire id for {Type} in protocol version {Version}", typeof(TPacket).FullName, _shard.Settings.GssProtocolVersion);
            return;
        }

        foreach (var client in scopedPlayers)
        {
            if (client == except)
            {
                continue;
            }

            bool shouldSend = client.Status.Equals(IPlayer.PlayerStatus.Playing) || client.Status.Equals(IPlayer.PlayerStatus.Loading);
            if (shouldSend)
            {
                client.NetChannels[ChannelType.UnreliableGss].SendGssChanges(entityId, typecode, update.Span);
            }
        }
    }

    public void SendToScoped<TNormal>(IEntity entity, TNormal message)
    where TNormal : class, IAero
    {
        if (!_scopedPlayersByEntity.TryGetValue(entity.EntityId, out _))
        {
            return;
        }

        if (!TryResolveGssMessageIds<TNormal>(out var typecode, out var messageId))
        {
            return;
        }

        // Serialize once; every recipient only pays for its own sequence number and headers
        message.SerializeToMemory(out var messageData);
        SendToScoped(entity, messageId, typecode, messageData.Span);
    }

    /// <summary>
    ///     Sends an already serialized Normal Aero message to every player that currently has
    ///     <paramref name="entity" /> scoped in, on the UnreliableGss channel.
    /// </summary>
    /// <param name="entity">The entity whose currently scoped-in players receive the message.</param>
    /// <param name="messageId">GSS message id of the serialized message.</param>
    /// <param name="typecode">GSS typecode the message rides on.</param>
    /// <param name="messageData">Serialized message body.</param>
    public void SendToScoped(IEntity entity, byte messageId, byte typecode, ReadOnlySpan<byte> messageData)
    {
        var entityId = entity.EntityId;
        if (!_scopedPlayersByEntity.TryGetValue(entityId, out var scopedPlayers))
        {
            return;
        }

        foreach (var client in scopedPlayers)
        {
            if (client.CanReceiveGSS)
            {
                client.NetChannels[ChannelType.UnreliableGss].SendGssMessage(entityId, messageId, typecode, messageData);
            }
        }
    }

    /// <summary>
    ///     Sends a Normal Aero message to every player that currently has <paramref name="entity" /> scoped in, on the
    ///     ReliableGss channel. Mirrors <see cref="SendToScoped{TNormal}(IEntity, TNormal)" /> but uses the reliable channel that the
    ///     server→client fire messages (e.g. WeaponProjectileFired) are sent on. Used for server-initiated (NPC) fire,
    ///     which has no owning client to echo the message back to.
    /// </summary>
    /// <typeparam name="TNormal">The Normal Aero message type to send.</typeparam>
    /// <param name="entity">The entity whose currently scoped-in players receive the message.</param>
    /// <param name="message">The message to send.</param>
    public void SendToScopedReliable<TNormal>(IEntity entity, TNormal message)
        where TNormal : class, IAero
    {
        if (!_scopedPlayersByEntity.TryGetValue(entity.EntityId, out _))
        {
            return;
        }

        if (!TryResolveGssMessageIds<TNormal>(out var typecode, out var messageId))
        {
            return;
        }

        // Serialize once; every recipient only pays for its own sequence number and headers
        message.SerializeToMemory(out var messageData);
        SendToScopedReliable(entity, messageId, typecode, messageData.Span);
    }

    /// <summary>
    ///     Sends an already serialized Normal Aero message to every player that currently has
    ///     <paramref name="entity" /> scoped in, on the ReliableGss channel.
    /// </summary>
    /// <param name="entity">The entity whose currently scoped-in players receive the message.</param>
    /// <param name="messageId">GSS message id of the serialized message.</param>
    /// <param name="typecode">GSS typecode the message rides on.</param>
    /// <param name="messageData">Serialized message body.</param>
    public void SendToScopedReliable(IEntity entity, byte messageId, byte typecode, ReadOnlySpan<byte> messageData)
    {
        var entityId = entity.EntityId;
        if (!_scopedPlayersByEntity.TryGetValue(entityId, out var scopedPlayers))
        {
            return;
        }

        foreach (var client in scopedPlayers)
        {
            if (client.CanReceiveGSS)
            {
                client.NetChannels[ChannelType.ReliableGss].SendGssMessage(entityId, messageId, typecode, messageData);
            }
        }
    }

    public void OnPlayerJoin(INetworkPlayer player)
    {
        var entities = _shard.Entities.Values;
        foreach (var entity in entities)
        {
            if (_scopedPlayersByEntity.TryGetValue(entity.EntityId, out var scopedPlayers) && scopedPlayers.Contains(player))
            {
                continue;
            }

            bool shouldBeScoped = ShouldBeScoped(player, entity);
            if (shouldBeScoped)
            {
                _queuedScopeIn.Enqueue(new ScopeInRequest { Player = player, Entity = entity });
            }
        }
    }

    public void OnPlayerLeft(INetworkPlayer player)
    {
        UnscopePlayer(player);
    }

    /// <summary>
    ///     Forgets which entities a player was scoped in on, without telling the client anything.
    /// </summary>
    /// <param name="player">The player whose scope state to drop.</param>
    public void UnscopePlayer(INetworkPlayer player)
    {
        foreach (var scopedPlayers in _scopedPlayersByEntity.Values)
        {
            scopedPlayers.Remove(player);
        }
    }

    // The client takes a checksum without a ref id as a mismatch and keeps asking, live sent both unreliable.
    // Views the server doesn't track get a keyframe instead, so the checksum pass picks them up again.
    private static void SendViewChecksum(INetworkClient client, ulong entityId, byte typecode, uint checksum, ushort clientRefId)
    {
        var channel = client.NetChannels[ChannelType.UnreliableGss];
        if (client.Views.TryGetRefId(entityId, typecode, out var refId) && clientRefId != refId)
        {
            channel.SendGssRefIdAssign(entityId, typecode, refId);
        }

        channel.SendChecksum(entityId, typecode, checksum);
    }

    private static int ScaledDeployableHealth(StaticDB.Records.dbcharacter.Deployable info, CharacterEntity owner)
    {
        if (owner == null || info.ScalingTableId == 0 || info.StandardHealth <= 0f || SDBInterface.GetMonsterScaling(owner.EffectiveLevel) is not { } scaling)
        {
            return info.StartHitpoints;
        }

        return Math.Max(1, (int)MathF.Round(info.StandardHealth * scaling.Health));
    }

    private static uint DeployableCollisionId(StaticDB.Records.dbcharacter.Deployable info, DeployableEntity entity)
    {
        var collisionId = info.CollisionId;
        var visualRecordId = info.Visualrec;
        if (visualRecordId == 0 && info.Visualgroup != 0)
        {
            var entries = SDBInterface.GetVisualInfoGroupEntries(info.Visualgroup)?.Where(entry => entry.SubgroupIndex == entity.VisualInfoGroupIndex).ToList();
            if (entries is { Count: > 0 })
            {
                var entry = entries[(int)(PRNG.PRNG.UInt((uint)(entity.EntityId >> 32) ^ (uint)entity.EntityId) % (uint)entries.Count)];
                visualRecordId = entry.VisualrecId;
                if (collisionId == 0)
                {
                    collisionId = entry.CollisionOverrideId;
                }
            }
        }

        if (collisionId == 0)
        {
            collisionId = SDBInterface.GetVisualRecord(visualRecordId)?.HitboxCollisionId ?? 0;
        }

        return collisionId;
    }

    private static bool IsCharacterView(GssCharacterView view) =>
        view is GssCharacterView.ObserverView
            or GssCharacterView.EquipmentView
            or GssCharacterView.CombatView
            or GssCharacterView.MovementView
            or GssCharacterView.TinyObjectView;

    private void SendViewChecksums()
    {
        var now = Environment.TickCount64;
        _viewChecksums.Clear();
        foreach (var client in _shard.Clients.Values)
        {
            if (!client.CanReceiveGSS)
            {
                continue;
            }

            foreach (var view in client.Views.Silent(now))
            {
                // The client still has the view, e.g. after a keyframe request for an entity out of its scope
                if (!_scopedPlayersByEntity.TryGetValue(view.EntityId, out var players) || !players.Contains(client))
                {
                    client.NetChannels[ChannelType.ReliableGss].SendScopeOut(view.EntityId, view.Typecode);
                    continue;
                }

                // The update goes out with the next flush, a checksum of it now would arrive first
                if (view.View.GetPackedChangesSize() > 0)
                {
                    continue;
                }

                if (!_viewChecksums.TryGetValue(view.View, out var checksum))
                {
                    checksum = view.View.SerializeToChecksum();
                    _viewChecksums[view.View] = checksum;
                }

                client.NetChannels[ChannelType.UnreliableGss].SendChecksum(view.EntityId, view.Typecode, checksum);
            }
        }
    }

    // Lairs and spawners remove themselves once they burst. Others that do, like some terminals, have no hit ability and
    // stay gone.
    private void RespawnLairs(ulong now)
    {
        foreach (var (id, entity) in _contentDeployables.ToList())
        {
            if (_shard.Entities.ContainsKey(entity.EntityId) || SDBInterface.GetDeployable(entity.Type) is not { HitAbilityid: > 0 })
            {
                continue;
            }

            if (_lairsGoneSince.TryAdd(id, now) || now < _lairsGoneSince[id] + _lairRespawnMs)
            {
                continue;
            }

            _lairsGoneSince.Remove(id);
            if (_shard.Content.Deployables.FirstOrDefault(placed => placed.Id == id) is { } placed)
            {
                SpawnContentDeployable(placed);
                _logger.Debug("{Lair} {Id} came back", _contentDeployables[id], id);
            }
        }
    }

    private void SpawnContentDeployable(ZoneDeployable deployable)
    {
        var entity = SpawnDeployable(deployable.Type, deployable.Position, deployable.Orientation);

        if (deployable.Type == LgvRental.TerminalTypeId)
        {
            LgvRental.SetUpTerminal(entity);
        }

        _contentDeployables[deployable.Id] = entity;
    }

    private TinyObjectEntity PlaceTinyObject(StaticDB.Records.dbcharacter.TinyObject tinyObjectInfo, Vector3 position, CharacterEntity container, uint containerIndex, Context parent)
    {
        var hostility = container.HostilityInfo;
        var tinyObjectEntity = new TinyObjectEntity(_shard, _shard.GetNextGuid(), tinyObjectInfo, position, hostility, container, containerIndex);
        tinyObjectEntity.PersonalFactionStance = container.PersonalFactionStance;
        if (tinyObjectEntity.Collision != null)
        {
            _shard.Physics.CreateKineticEntity(tinyObjectEntity);
            _shard.Physics.UpdateEntity(tinyObjectEntity);
        }

        Add(tinyObjectEntity.EntityId, tinyObjectEntity);
        container.SetTinyObject(containerIndex, tinyObjectEntity.Data);

        if (tinyObjectEntity.SpawnEffectId != 0)
        {
            _shard.Abilities.DoApplyEffect(tinyObjectEntity.SpawnEffectId, tinyObjectEntity, new Context(_shard, tinyObjectEntity)
            {
                InitTime = _shard.CurrentTime,
                Initiator = parent?.Initiator ?? container,
                DamagePoints = parent?.DamagePoints ?? 0,
                DamageType = parent?.DamageType ?? 0,
                ScaleMultiplier = parent?.ScaleMultiplier ?? 0f,
                SourceAbilityId = parent?.SourceAbilityId ?? 0,
            });
        }

        return tinyObjectEntity;
    }

    private bool ShouldBeScoped(INetworkPlayer player, IEntity entity)
    {
        if (player.CharacterEntity == null)
        {
            // If we somehow don't have a CharacterEntity, we can't check positions.
            return false;
        }

        float distanceThreshold = entity.GetScopeRange();
        var entityPosition = entity.Position;

        if (entity is CharacterEntity { IsHidden: true })
        {
            // Server-only NPC (turret gunner). The original server references it only through the owning turret's
            // GunnerId and never sends a Character view for it.
            return false;
        }

        if (entity == player.CharacterEntity)
        {
            // Players local character should probably always be scoped in
            return true;
        }
        else if (entity == player.CharacterEntity.AttachedToEntity)
        {
            // If players local character is attached to something, don't scope that out
            return true;
        }
        else if (entity.IsGlobalScope())
        {
            return true;
        }
        else
        {
            var playerPosition = player.CharacterEntity.Position;
            float distance = Vector3.Distance(entityPosition, playerPosition);
            return distance <= distanceThreshold;
        }
    }

    /// <summary>
    ///     Resolve the GSS typecode and message id a Normal Aero message type is sent with
    /// </summary>
    /// <typeparam name="TNormal">The Normal Aero message type to resolve</typeparam>
    /// <param name="typecode">GSS typecode the message rides on</param>
    /// <param name="messageId">GSS message id of the message</param>
    /// <returns>true if the wire ids could be resolved, false otherwise</returns>
    private bool TryResolveGssMessageIds<TNormal>(out byte typecode, out byte messageId)
        where TNormal : class, IAero
    {
        if (!WireIds.TryGetGssWireIds(typeof(TNormal), _shard.Settings.GssProtocolVersion, out typecode, out messageId) || messageId == 0)
        {
            _logger.Error("Could not resolve GSS wire ids for {Type} in protocol version {Version}", typeof(TNormal).FullName, _shard.Settings.GssProtocolVersion);
            typecode = 0;
            messageId = 0;
            return false;
        }

        return true;
    }

    private void OnAddedEntity(IEntity entity)
    {
        foreach (var client in _shard.Clients.Values)
        {
            if (client.CanReceiveGSS && ShouldBeScoped(client, entity))
            {
                ScopeIn(client, entity);
            }
        }
    }

    private void OnRemovedEntity(IEntity entity)
    {
        if (_scopedPlayersByEntity.TryGetValue(entity.EntityId, out var scopedPlayers))
        {
            foreach (var client in scopedPlayers)
            {
                ScopeOut(client, entity);
            }
        }
    }

    private class ScopeInRequest
    {
        public INetworkPlayer Player;
        public IEntity Entity;
    }

    private class Lifetime
    {
        public ulong ExpireAt;
    }
}