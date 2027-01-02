namespace GameServer.StaticDB;

using System;
using System.Collections.Generic;
using System.Linq;
using FauFau.Formats;
using Records.apt;
using Records.aptfs;
using Records.clientmissions;
using Records.dbcharacter;
using Records.dbconfig;
using Records.dbelitelevels;
using Records.dbencounterdata;
using Records.dbitems;
using Records.dbphysicsmaterials;
using Records.dbvisualrecords;
using Records.dbzonemetadata;
using Records.vcs;
using Serilog;
using Shared.Common;

public class StaticDBLoader : ISDBLoader
{
    private static readonly SnakeCasePropertyNamingPolicy _policy = new SnakeCasePropertyNamingPolicy();
    private static readonly ILogger _logger = Log.ForContext<StaticDBLoader>();
    private static readonly Dictionary<string, string> _manualNameConversions = new()
    {
        { "DamageType", "damageType" }, // InflictDamageCommandDef and HealDamageCommandDef
        { "OrnamentsMapGroupId1", "ornaments_map_group_id_1" }, // dbitems::Weapons
        { "OrnamentsMapGroupId2", "ornaments_map_group_id_2" }, // dbitems::Weapons
        { "FlightFx1stPersonId", "flight_fx_1st_person_id" }, // dbitems::Ammo,
        { "IconId", "iconId" }, // dbencounterdata::MapMarkerInfo
        { "IntroRadioId", "introRadioId" }, // dbencounterdata::MapMarkerInfo
        { "Stage2RadioId", "stage2RadioId" }, // dbencounterdata::MapMarkerInfo
        { "Stage3RadioId", "stage3RadioId" }, // dbencounterdata::MapMarkerInfo
        { "Stage4RadioId", "stage4RadioId" }, // dbencounterdata::MapMarkerInfo
        { "Stage5RadioId", "stage5RadioId" }, // dbencounterdata::MapMarkerInfo
        { "ShowNavigation", "showNavigation" }, // dbencounterdata::MapMarkerInfo
        { "HideCasing", "hideCasing" }, // dbencounterdata::MapMarkerInfo
        { "BroadcastPriority", "broadcastPriority" }, // dbencounterdata::MapMarkerInfo
        { "IgnoreSIN", "ignoreSIN" }, // dbencounterdata::MapMarkerInfo
        { "ShowWaypoint", "showWaypoint" }, // dbencounterdata::MapMarkerInfo
        { "ZoneType", "zoneType" }, // dbzonemetadata::ZoneRecord
    };
    private static StaticDBView _sdb;

    public StaticDBLoader(StaticDBView instance)
    {
        _sdb = instance;
    }

    public Dictionary<uint, List<AbilityGroupPassive>> LoadAbilityGroupPassive()
    {
        return LoadStaticDB<AbilityGroupPassive>("dbcharacter::AbilityGroupPassive")
        .GroupBy(row => row.Groupid)
        .ToDictionary(group => group.Key, group => group.ToList());
    }

    public Dictionary<uint, List<AbilityGroupModule>> LoadAbilityGroupModule()
    {
        return LoadStaticDB<AbilityGroupModule>("dbcharacter::AbilityGroupModule")
        .GroupBy(row => row.Groupid)
        .ToDictionary(group => group.Key, group => group.ToList());
    }

    public Dictionary<uint, CharCreateLoadout> LoadCharCreateLoadout()
    {
        return LoadStaticDB<CharCreateLoadout>("dbcharacter::CharCreateLoadout")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, Dictionary<byte, CharCreateLoadoutSlots>> LoadCharCreateLoadoutSlots()
    {
        return LoadStaticDB<CharCreateLoadoutSlots>("dbcharacter::CharCreateLoadoutSlots")
        .GroupBy(row => row.LoadoutId)
        .ToDictionary(group => group.Key, group => group.ToDictionary(row => row.SlotType, row => row));
    }

    public Dictionary<uint, Deployable> LoadDeployable()
    {
        return LoadStaticDB<Deployable>("dbcharacter::Deployable")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, DeployableFunction> LoadDeployableFunction()
    {
        return LoadStaticDB<DeployableFunction>("dbcharacter::DeployableFunction")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, DeployableCategory> LoadDeployableCategory()
    {
        return LoadStaticDB<DeployableCategory>("dbcharacter::DeployableCategory")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, Faction> LoadFaction()
    {
        return LoadStaticDB<Faction>("dbcharacter::Faction")
            .ToDictionary(row => row.Id);
    }

    public List<FactionRelations> LoadFactionRelations()
    {
        return LoadStaticDB<FactionRelations>("dbcharacter::FactionRelations")
            .ToList();
    }

    public Dictionary<uint, List<FactionReputations>> LoadFactionReputations()
    {
        return LoadStaticDB<FactionReputations>("dbcharacter::FactionReputations")
        .GroupBy(row => row.FactionId)
        .ToDictionary(group => group.Key, group => group.ToList());
    }

    public Dictionary<uint, List<HitFeedbackEntry>> LoadHitFeedbackEntry()
    {
        return LoadStaticDB<HitFeedbackEntry>("dbcharacter::HitFeedbackEntry")
        .GroupBy(row => row.HitfeedbackId)
        .ToDictionary(group => group.Key, group => group.ToList());
    }

    public Dictionary<uint, MonsterVisualOptions> LoadMonsterVisualOptions()
    {
        return LoadStaticDB<MonsterVisualOptions>("dbcharacter::MonsterVisualOptions")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, List<MonsterVisualOption>> LoadMonsterVisualOption()
    {
        return LoadStaticDB<MonsterVisualOption>("dbcharacter::MonsterVisualOption")
        .GroupBy(row => row.Parent)
        .ToDictionary(group => group.Key, group => group.ToList());
    }

    public Dictionary<uint, Monster> LoadMonster()
    {
        return LoadStaticDB<Monster>("dbcharacter::Monster")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, uint[]> LoadMonsterItemTags()
    {
        return LoadStaticDB<MonsterItemTags>("dbcharacter::MonsterItemTags")
        .GroupBy(row => row.ObjectId)
        .ToDictionary(group => group.Key, group => group.Select(row => row.TagId).ToArray());
    }

    public Dictionary<uint, Mission> LoadAchievements()
    {
        return LoadStaticDB<Mission>("clientmissions::Mission")
        .Where(row => row.IsAchievement != 0)
        .ToDictionary(row => row.Id);
    }

    public Dictionary<byte, MonsterScaling> LoadMonsterScaling()
    {
        return LoadStaticDB<MonsterScaling>("dbcharacter::MonsterScaling")
        .GroupBy(row => row.Level)
        .ToDictionary(group => group.Key, group => group.First());
    }

    // Indexed by monster, then by attribute, so a monster lookup does not have to walk the whole table
    public Dictionary<uint, Dictionary<ushort, MonsterAttributeRange>> LoadMonsterAttributeRange()
    {
        return LoadStaticDB<MonsterAttributeRange>("dbcharacter::MonsterAttributeRange")
        .GroupBy(row => row.MonsterId)
        .ToDictionary(group => group.Key, group => group.GroupBy(row => row.AttributeId).ToDictionary(dupe => dupe.Key, dupe => dupe.Last()));
    }

    public Dictionary<uint, Head> LoadHeads()
    {
        return LoadStaticDB<Head>("dbcharacter::Head")
        .ToDictionary(row => row.HeadId);
    }

    public Dictionary<uint, HeadAccessory> LoadHeadAccessories()
    {
        return LoadStaticDB<HeadAccessory>("dbcharacter::HeadAccessory")
        .ToDictionary(row => row.HaId);
    }

    public Dictionary<uint, List<uint>> LoadHeadHeadAccessories()
    {
        return LoadStaticDB<HeadHeadAccessory>("dbcharacter::HeadHeadAccessory")
        .GroupBy(r => r.HeadId)
        .ToDictionary(g => g.Key, g => g.Select(r => r.HeadaccessoryId).ToList());
    }

    public Dictionary<uint, XPRewardType> LoadXPRewardType()
    {
        return LoadStaticDB<XPRewardType>("dbcharacter::XPRewardType")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, Turret> LoadTurret()
    {
        return LoadStaticDB<Turret>("dbcharacter::Turret")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, List<TurretWeapon>> LoadTurretWeapon()
    {
        return LoadStaticDB<TurretWeapon>("dbcharacter::TurretWeapon")
            .GroupBy(row => row.TurretTypeId)
            .ToDictionary(group => group.Key, group => group.ToList());
    }

    public Dictionary<uint, MapMarkerInfo> LoadMapMarkerInfo()
    {
        return LoadStaticDB<MapMarkerInfo>("dbencounterdata::MapMarkerInfo")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, SinCardTemplate> LoadSinCardTemplate()
    {
        return LoadStaticDB<SinCardTemplate>("dbencounterdata::SinCardTemplate")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, WarpaintPalette> LoadWarpaintPalettes()
    {
        return LoadStaticDB<WarpaintPalette>("dbvisualrecords::WarpaintPalette")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, VisualRecord> LoadVisualRecord()
    {
        return LoadStaticDB<VisualRecord>("dbvisualrecords::VisualRecord")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, List<VisualInfoGroupEntry>> LoadVisualInfoGroupEntries()
    {
        return LoadStaticDB<VisualInfoGroupEntry>("dbvisualrecords::VisualInfoGroupEntry")
        .GroupBy(row => row.VisualinfoGroupId)
        .ToDictionary(group => group.Key, group => group.ToList());
    }

    public Dictionary<uint, Dictionary<string, System.Numerics.Vector3>> LoadHardpoints()
    {
        return LoadStaticDB<Hardpoints>("dbvisualrecords::Hardpoints")
        .Where(row => row.Transform?.w != null)
        .GroupBy(row => row.MeshAssetId)
        .ToDictionary(group => group.Key, group => group
            .GroupBy(row => row.Name)
            .ToDictionary(named => named.Key, named => new System.Numerics.Vector3(named.First().Transform.w.x, named.First().Transform.w.y, named.First().Transform.w.z)));
    }

    public Dictionary<uint, uint> LoadVisualRecordMeshes()
    {
        return LoadStaticDB<VisualRecordLod>("dbvisualrecords::VisualRecordLod")
        .Where(row => row.MeshAssetId != 0)
        .GroupBy(row => row.VisualRecordId)
        .ToDictionary(group => group.Key, group => group.OrderBy(row => row.Order).First().MeshAssetId);
    }

    public Dictionary<uint, AttributeCategory> LoadAttributeCategory()
    {
        return LoadStaticDB<AttributeCategory>("dbitems::AttributeCategory")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, AttributeDefinition> LoadAttributeDefinition()
    {
        return LoadStaticDB<AttributeDefinition>("dbitems::AttributeDefinition")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<string, ConsoleVariable> LoadConsoleVariables()
    {
        var result = new Dictionary<string, ConsoleVariable>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in LoadStaticDB<ConsoleVariable>("dbconfig::ConsoleVariable"))
        {
            result[row.Name] = row;
        }

        return result;
    }

    // Indexed by item, then by attribute, so an item lookup does not have to walk the whole table
    public Dictionary<uint, Dictionary<ushort, AttributeRange>> LoadAttributeRange()
    {
        // There are duplicates, like item 78084 which has the range attribute twice. Ingame, it seems too use only one result for that one, so chosing to do the same here.
        return LoadStaticDB<AttributeRange>("dbitems::AttributeRange")
        .GroupBy(row => row.ItemId)
        .ToDictionary(group => group.Key, group => group.GroupBy(row => row.AttributeId).ToDictionary(dupe => dupe.Key, dupe => dupe.Last()));
    }

    // Indexed by item, then by attribute category, so an item lookup does not have to walk the whole table
    public Dictionary<uint, Dictionary<ushort, ItemModuleScalars>> LoadItemModuleScalars()
    {
        return LoadStaticDB<ItemModuleScalars>("dbitems::ItemModuleScalars")
        .GroupBy(row => row.ItemId)
        .ToDictionary(group => group.Key, group => group.ToDictionary(row => row.AttributeCategory));
    }

    // Indexed by item, then by attribute category, so an item lookup does not have to walk the whole table
    public Dictionary<uint, Dictionary<ushort, ItemCharacterScalars>> LoadItemCharacterScalars()
    {
        return LoadStaticDB<ItemCharacterScalars>("dbitems::ItemCharacterScalars")
        .GroupBy(row => row.ItemId)
        .ToDictionary(group => group.Key, group => group.ToDictionary(row => row.AttributeCategory));
    }

    public Dictionary<uint, RootItem> LoadRootItem()
    {
        return LoadStaticDB<RootItem>("dbitems::RootItem")
        .ToDictionary(row => row.SdbId);
    }

    public Dictionary<uint, Battleframe> LoadBattleframe()
    {
        return LoadStaticDB<Battleframe>("dbitems::Battleframe")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, ItemModule> LoadItemModule()
    {
        return LoadStaticDB<ItemModule>("dbitems::ItemModule")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, PerkModule> LoadPerkModule()
    {
        return LoadStaticDB<PerkModule>("dbitems::PerkModule")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, ushort[]> LoadItemCertificateRequirements()
    {
        return LoadStaticDB<ItemCertificateRequirements>("dbitems::ItemCertificateRequirements")
        .GroupBy(row => row.ItemId)
        .ToDictionary(group => group.Key, group => group.Select(row => row.RequiredCertificate).ToArray());
    }

    public Dictionary<uint, EliteLevelsUpgradeTable> LoadEliteLevelsUpgradeTable()
    {
        return LoadStaticDB<EliteLevelsUpgradeTable>("dbelitelevels::EliteLevelsUpgradeTable")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, float[]> LoadEliteLevelsTableEntries()
    {
        return LoadStaticDB<EliteLevelsTableEntries>("dbelitelevels::EliteLevelsTableEntries")
        .GroupBy(row => row.TableId)
        .ToDictionary(group => group.Key, group => group.OrderBy(row => row.UpgradeLevel).Select(row => row.Bonus).ToArray());
    }

    public Dictionary<uint, EliteLevelsSelectionTable[]> LoadEliteLevelsSelectionTable()
    {
        return LoadStaticDB<EliteLevelsSelectionTable>("dbelitelevels::EliteLevelsSelectionTable")
        .GroupBy(row => row.TableId)
        .ToDictionary(group => group.Key, group => group.ToArray());
    }

    public Dictionary<uint, EliteLevelsItemTable> LoadEliteLevelsItemTable()
    {
        return LoadStaticDB<EliteLevelsItemTable>("dbelitelevels::EliteLevelsItemTable")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, List<BattleframeVisuals>> LoadBattleframeVisuals()
    {
        return LoadStaticDB<BattleframeVisuals>("dbitems::BattleframeVisuals")
        .GroupBy(row => row.VisualGroup)
        .ToDictionary(group => group.Key, group => group.ToList());
    }

    public Dictionary<uint, EmoteRecord> LoadEmotes()
    {
        return LoadStaticDB<EmoteRecord>("dbcharacter::EmoteRecord")
        .ToDictionary(row => (uint)row.Id);
    }

    public Dictionary<uint, VoiceSet> LoadVoiceSets()
    {
        return LoadStaticDB<VoiceSet>("dbcharacter::VoiceSet")
        .ToDictionary(row => row.Id);
    }

    /// <summary>Anim network (.anet) asset ids keyed by the .anmd asset id that visual records name as their animnetwork.</summary>
    /// <returns>The .anet ids of each .anmd.</returns>
    public Dictionary<uint, List<uint>> LoadAnetAnmdDeps()
    {
        return LoadStaticDB<AnetAnmdDeps>("dbvisualrecords::AnetAnmdDeps")
        .GroupBy(row => row.AnmdAssetId)
        .ToDictionary(group => group.Key, group => group.Select(row => row.AnetAssetId).ToList());
    }

    public Dictionary<uint, List<MonsterSlot>> LoadMonsterSlot()
    {
        return LoadStaticDB<MonsterSlot>("dbitems::MonsterSlot")
        .GroupBy(row => row.MonsterId)
        .ToDictionary(group => group.Key, group => group.ToList());
    }

    public Dictionary<uint, List<BattleframeSlot>> LoadBattleframeSlot()
    {
        return LoadStaticDB<BattleframeSlot>("dbitems::BattleframeSlot")
        .GroupBy(row => row.BattleframeId)
        .ToDictionary(group => group.Key, group => group.ToList());
    }

    public Dictionary<uint, List<BackpackSlot>> LoadBackpackSlot()
    {
        return LoadStaticDB<BackpackSlot>("dbitems::BackpackSlot")
        .GroupBy(row => row.BackpackId)
        .ToDictionary(group => group.Key, group => group.ToList());
    }

    public Dictionary<uint, LoadoutSlot> LoadLoadoutSlot()
    {
        return LoadStaticDB<LoadoutSlot>("dbitems::LoadoutSlot")
        .GroupBy(row => row.Id)
        .ToDictionary(group => group.Key, group => group.First());
    }

    public Dictionary<uint, AbilityModule> LoadAbilityModule()
    {
        return LoadStaticDB<AbilityModule>("dbitems::AbilityModule")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, CarryableObject> LoadCarryableObject()
    {
        return LoadStaticDB<CarryableObject>("dbitems::CarryableObject")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, BaseCommandDef> LoadBaseCommandDef()
    {
        return LoadStaticDB<BaseCommandDef>("apt::BaseCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, CommandType> LoadCommandType()
    {
        return LoadStaticDB<CommandType>("apt::CommandType")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, AbilityData> LoadAbilityData()
    {
        return LoadStaticDB<AbilityData>("apt::AbilityData")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, ActiveInitiationCommandDef> LoadActiveInitiationCommandDef()
    {
        return LoadStaticDB<ActiveInitiationCommandDef>("apt::ActiveInitiationCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, ImpactApplyEffectCommandDef> LoadImpactApplyEffectCommandDef()
    {
        return LoadStaticDB<ImpactApplyEffectCommandDef>("apt::ImpactApplyEffectCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, ImpactToggleEffectCommandDef> LoadImpactToggleEffectCommandDef()
    {
        return LoadStaticDB<ImpactToggleEffectCommandDef>("apt::ImpactToggleEffectCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, ConditionalBranchCommandDef> LoadConditionalBranchCommandDef()
    {
        return LoadStaticDB<ConditionalBranchCommandDef>("apt::ConditionalBranchCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, WhileLoopCommandDef> LoadWhileLoopCommandDef()
    {
        return LoadStaticDB<WhileLoopCommandDef>("apt::WhileLoopCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, LogicNegateCommandDef> LoadLogicNegateCommandDef()
    {
        return LoadStaticDB<LogicNegateCommandDef>("apt::LogicNegateCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, LogicOrCommandDef> LoadLogicOrCommandDef()
    {
        return LoadStaticDB<LogicOrCommandDef>("apt::LogicOrCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, LogicOrChainCommandDef> LoadLogicOrChainCommandDef()
    {
        return LoadStaticDB<LogicOrChainCommandDef>("apt::LogicOrChainCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, LogicAndChainCommandDef> LoadLogicAndChainCommandDef()
    {
        return LoadStaticDB<LogicAndChainCommandDef>("apt::LogicAndChainCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, CallCommandDef> LoadCallCommandDef()
    {
        return LoadStaticDB<CallCommandDef>("apt::CallCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, InstantActivationCommandDef> LoadInstantActivationCommandDef()
    {
        return LoadStaticDB<InstantActivationCommandDef>("apt::InstantActivationCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, StagedActivationCommandDef> LoadStagedActivationCommandDef()
    {
        return LoadStaticDB<StagedActivationCommandDef>("apt::StagedActivationCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, StatusEffectData> LoadStatusEffectData()
    {
        return LoadStaticDB<StatusEffectData>("apt::StatusEffectData")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, HashSet<uint>> LoadStatusEffectTags()
    {
        return LoadStaticDB<StatusEffectTags>("apt::StatusEffectTags")
               .GroupBy(row => row.TagtypeId)
            .ToDictionary(group => group.Key, group => group.Select(item => item.StatusfxId).ToHashSet());
    }

    public Dictionary<uint, TargetPBAECommandDef> LoadTargetPBAECommandDef()
    {
        return LoadStaticDB<TargetPBAECommandDef>("apt::TargetPBAECommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetConeAECommandDef> LoadTargetConeAECommandDef()
    {
        return LoadStaticDB<TargetConeAECommandDef>("apt::TargetConeAECommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetClearCommandDef> LoadTargetClearCommandDef()
    {
        return LoadStaticDB<TargetClearCommandDef>("apt::TargetClearCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetSelfCommandDef> LoadTargetSelfCommandDef()
    {
        return LoadStaticDB<TargetSelfCommandDef>("apt::TargetSelfCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetInitiatorCommandDef> LoadTargetInitiatorCommandDef()
    {
        return LoadStaticDB<TargetInitiatorCommandDef>("apt::TargetInitiatorCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetSwapCommandDef> LoadTargetSwapCommandDef()
    {
        return LoadStaticDB<TargetSwapCommandDef>("apt::TargetSwapCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetStackEmptyCommandDef> LoadTargetStackEmptyCommandDef()
    {
        return LoadStaticDB<TargetStackEmptyCommandDef>("apt::TargetStackEmptyCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, PeekTargetsCommandDef> LoadPeekTargetsCommandDef()
    {
        return LoadStaticDB<PeekTargetsCommandDef>("apt::PeekTargetsCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, PopTargetsCommandDef> LoadPopTargetsCommandDef()
    {
        return LoadStaticDB<PopTargetsCommandDef>("apt::PopTargetsCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, PushTargetsCommandDef> LoadPushTargetsCommandDef()
    {
        return LoadStaticDB<PushTargetsCommandDef>("apt::PushTargetsCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetFriendliesCommandDef> LoadTargetFriendliesCommandDef()
    {
        return LoadStaticDB<TargetFriendliesCommandDef>("aptfs::TargetFriendliesCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetByEffectCommandDef> LoadTargetByEffectCommandDef()
    {
        return LoadStaticDB<TargetByEffectCommandDef>("aptfs::TargetByEffectCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetByEffectTagCommandDef> LoadTargetByEffectTagCommandDef()
    {
        return LoadStaticDB<TargetByEffectTagCommandDef>("aptfs::TargetByEffectTagCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetOwnerCommandDef> LoadTargetOwnerCommandDef()
    {
        return LoadStaticDB<TargetOwnerCommandDef>("aptfs::TargetOwnerCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetByObjectTypeCommandDef> LoadTargetByObjectTypeCommandDef()
    {
        return LoadStaticDB<TargetByObjectTypeCommandDef>("aptfs::TargetByObjectTypeCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetHostilesCommandDef> LoadTargetHostilesCommandDef()
    {
        return LoadStaticDB<TargetHostilesCommandDef>("aptfs::TargetHostilesCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetByCharacterStateCommandDef>  LoadTargetByCharacterStateCommandDef()
    {
        return LoadStaticDB<TargetByCharacterStateCommandDef>("aptfs::TargetByCharacterStateCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, InflictDamageCommandDef> LoadInflictDamageCommandDef()
    {
        return LoadStaticDB<InflictDamageCommandDef>("aptfs::InflictDamageCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, ForcePushCommandDef> LoadForcePushCommandDef()
    {
        return LoadStaticDB<ForcePushCommandDef>("aptfs::ForcePushCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequestBattleFrameListCommandDef> LoadRequestBattleFrameListCommandDef()
    {
        return LoadStaticDB<RequestBattleFrameListCommandDef>("aptfs::RequestBattleFrameListCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, ApplyImpulseCommandDef> LoadApplyImpulseCommandDef()
    {
        return LoadStaticDB<ApplyImpulseCommandDef>("aptfs::ApplyImpulseCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, DeployableCalldownCommandDef> LoadDeployableCalldownCommandDef()
    {
        return LoadStaticDB<DeployableCalldownCommandDef>("aptfs::DeployableCalldownCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, VehicleCalldownCommandDef> LoadVehicleCalldownCommandDef()
    {
        return LoadStaticDB<VehicleCalldownCommandDef>("aptfs::VehicleCalldownCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, FireProjectileCommandDef> LoadFireProjectileCommandDef()
    {
        return LoadStaticDB<FireProjectileCommandDef>("aptfs::FireProjectileCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, ResourceNodeBeaconCalldownCommandDef> LoadResourceNodeBeaconCalldownCommandDef()
    {
        return LoadStaticDB<ResourceNodeBeaconCalldownCommandDef>("aptfs::ResourceNodeBeaconCalldownCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, AttemptToCalldownVehicleCommandDef> LoadAttemptToCalldownVehicleCommandDef()
    {
        return LoadStaticDB<AttemptToCalldownVehicleCommandDef>("aptfs::AttemptToCalldownVehicleCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RegisterClientProximityCommandDef> LoadRegisterClientProximityCommandDef()
    {
        return LoadStaticDB<RegisterClientProximityCommandDef>("aptfs::RegisterClientProximityCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, CombatFlagsCommandDef> LoadCombatFlagsCommandDef()
    {
        return LoadStaticDB<CombatFlagsCommandDef>("aptfs::CombatFlagsCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, ApplyFreezeCommandDef> LoadApplyFreezeCommandDef()
    {
        return LoadStaticDB<ApplyFreezeCommandDef>("aptfs::ApplyFreezeCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, OrientationLockCommandDef> LoadOrientationLockCommandDef()
    {
        return LoadStaticDB<OrientationLockCommandDef>("aptfs::OrientationLockCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, StatModifierCommandDef> LoadStatModifierCommandDef()
    {
        return LoadStaticDB<StatModifierCommandDef>("aptfs::StatModifierCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireAimModeCommandDef> LoadRequireAimModeCommandDef()
    {
        return LoadStaticDB<RequireAimModeCommandDef>("aptfs::RequireAimModeCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireArmyCommandDef> LoadRequireArmyCommandDef()
    {
        return LoadStaticDB<RequireArmyCommandDef>("aptfs::RequireArmyCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireBackstabCommandDef> LoadRequireBackstabCommandDef()
    {
        return LoadStaticDB<RequireBackstabCommandDef>("aptfs::RequireBackstabCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireBulletHitCommandDef> LoadRequireBulletHitCommandDef()
    {
        return LoadStaticDB<RequireBulletHitCommandDef>("aptfs::RequireBulletHitCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireCAISStateCommandDef> LoadRequireCAISStateCommandDef()
    {
        return LoadStaticDB<RequireCAISStateCommandDef>("aptfs::RequireCAISStateCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireCStateCommandDef> LoadRequireCStateCommandDef()
    {
        return LoadStaticDB<RequireCStateCommandDef>("aptfs::RequireCStateCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireDamageResponseCommandDef> LoadRequireDamageResponseCommandDef()
    {
        return LoadStaticDB<RequireDamageResponseCommandDef>("aptfs::RequireDamageResponseCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireEliteLevelCommandDef> LoadRequireEliteLevelCommandDef()
    {
        return LoadStaticDB<RequireEliteLevelCommandDef>("aptfs::RequireEliteLevelCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireEnergyByRangeCommandDef> LoadRequireEnergyByRangeCommandDef()
    {
        return LoadStaticDB<RequireEnergyByRangeCommandDef>("aptfs::RequireEnergyByRangeCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireEnergyCommandDef> LoadRequireEnergyCommandDef()
    {
        return LoadStaticDB<RequireEnergyCommandDef>("aptfs::RequireEnergyCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireEnergyFromTargetCommandDef> LoadRequireEnergyFromTargetCommandDef()
    {
        return LoadStaticDB<RequireEnergyFromTargetCommandDef>("aptfs::RequireEnergyFromTargetCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireEquippedItemCommandDef> LoadRequireEquippedItemCommandDef()
    {
        return LoadStaticDB<RequireEquippedItemCommandDef>("aptfs::RequireEquippedItemCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireFriendsCommandDef> LoadRequireFriendsCommandDef()
    {
        return LoadStaticDB<RequireFriendsCommandDef>("aptfs::RequireFriendsCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireHasCertificateCommandDef> LoadRequireHasCertificateCommandDef()
    {
        return LoadStaticDB<RequireHasCertificateCommandDef>("aptfs::RequireHasCertificateCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireHasEffectCommandDef> LoadRequireHasEffectCommandDef()
    {
        return LoadStaticDB<RequireHasEffectCommandDef>("aptfs::RequireHasEffectCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireHasEffectTagCommandDef> LoadRequireHasEffectTagCommandDef()
    {
        return LoadStaticDB<RequireHasEffectTagCommandDef>("aptfs::RequireHasEffectTagCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireHasItemCommandDef> LoadRequireHasItemCommandDef()
    {
        return LoadStaticDB<RequireHasItemCommandDef>("aptfs::RequireHasItemCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireHasUnlockCommandDef> LoadRequireHasUnlockCommandDef()
    {
        return LoadStaticDB<RequireHasUnlockCommandDef>("aptfs::RequireHasUnlockCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireHeadshotCommandDef> LoadRequireHeadshotCommandDef()
    {
        return LoadStaticDB<RequireHeadshotCommandDef>("aptfs::RequireHeadshotCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireInCombatCommandDef> LoadRequireInCombatCommandDef()
    {
        return LoadStaticDB<RequireInCombatCommandDef>("aptfs::RequireInCombatCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireInRangeCommandDef> LoadRequireInRangeCommandDef()
    {
        return LoadStaticDB<RequireInRangeCommandDef>("aptfs::RequireInRangeCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireInVehicleCommandDef> LoadRequireInVehicleCommandDef()
    {
        return LoadStaticDB<RequireInVehicleCommandDef>("aptfs::RequireInVehicleCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireIsNPCCommandDef> LoadRequireIsNPCCommandDef()
    {
        return LoadStaticDB<RequireIsNPCCommandDef>("aptfs::RequireIsNPCCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireItemAttributeCommandDef> LoadRequireItemAttributeCommandDef()
    {
        return LoadStaticDB<RequireItemAttributeCommandDef>("aptfs::RequireItemAttributeCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireItemDurabilityCommandDef> LoadRequireItemDurabilityCommandDef()
    {
        return LoadStaticDB<RequireItemDurabilityCommandDef>("aptfs::RequireItemDurabilityCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireJumpedCommandDef> LoadRequireJumpedCommandDef()
    {
        return LoadStaticDB<RequireJumpedCommandDef>("aptfs::RequireJumpedCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireLevelCommandDef> LoadRequireLevelCommandDef()
    {
        return LoadStaticDB<RequireLevelCommandDef>("aptfs::RequireLevelCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireLineOfSightCommandDef> LoadRequireLineOfSightCommandDef()
    {
        return LoadStaticDB<RequireLineOfSightCommandDef>("aptfs::RequireLineOfSightCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequirementServerCommandDef> LoadRequirementServerCommandDef()
    {
        return LoadStaticDB<RequirementServerCommandDef>("aptfs::RequirementServerCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireMovementFlagsCommandDef> LoadRequireMovementFlagsCommandDef()
    {
        return LoadStaticDB<RequireMovementFlagsCommandDef>("aptfs::RequireMovementFlagsCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireMovestateCommandDef> LoadRequireMovestateCommandDef()
    {
        return LoadStaticDB<RequireMovestateCommandDef>("aptfs::RequireMovestateCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireMovingCommandDef> LoadRequireMovingCommandDef()
    {
        return LoadStaticDB<RequireMovingCommandDef>("aptfs::RequireMovingCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireNeedsAmmoCommandDef> LoadRequireNeedsAmmoCommandDef()
    {
        return LoadStaticDB<RequireNeedsAmmoCommandDef>("aptfs::RequireNeedsAmmoCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireNotRespawnedCommandDef> LoadRequireNotRespawnedCommandDef()
    {
        return LoadStaticDB<RequireNotRespawnedCommandDef>("aptfs::RequireNotRespawnedCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequirePermissionCommandDef> LoadRequirePermissionCommandDef()
    {
        return LoadStaticDB<RequirePermissionCommandDef>("aptfs::RequirePermissionCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireProjectileSlopeCommandDef> LoadRequireProjectileSlopeCommandDef()
    {
        return LoadStaticDB<RequireProjectileSlopeCommandDef>("aptfs::RequireProjectileSlopeCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireReloadCommandDef> LoadRequireReloadCommandDef()
    {
        return LoadStaticDB<RequireReloadCommandDef>("aptfs::RequireReloadCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireResourceCommandDef> LoadRequireResourceCommandDef()
    {
        return LoadStaticDB<RequireResourceCommandDef>("aptfs::RequireResourceCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireResourceFromTargetCommandDef> LoadRequireResourceFromTargetCommandDef()
    {
        return LoadStaticDB<RequireResourceFromTargetCommandDef>("aptfs::RequireResourceFromTargetCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireSinAcquiredCommandDef> LoadRequireSinAcquiredCommandDef()
    {
        return LoadStaticDB<RequireSinAcquiredCommandDef>("aptfs::RequireSinAcquiredCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireSprintModifierCommandDef> LoadRequireSprintModifierCommandDef()
    {
        return LoadStaticDB<RequireSprintModifierCommandDef>("aptfs::RequireSprintModifierCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireSquadLeaderCommandDef> LoadRequireSquadLeaderCommandDef()
    {
        return LoadStaticDB<RequireSquadLeaderCommandDef>("aptfs::RequireSquadLeaderCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireSuperChargeCommandDef> LoadRequireSuperChargeCommandDef()
    {
        return LoadStaticDB<RequireSuperChargeCommandDef>("aptfs::RequireSuperChargeCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireTookDamageCommandDef> LoadRequireTookDamageCommandDef()
    {
        return LoadStaticDB<RequireTookDamageCommandDef>("aptfs::RequireTookDamageCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireWeaponArmedCommandDef> LoadRequireWeaponArmedCommandDef()
    {
        return LoadStaticDB<RequireWeaponArmedCommandDef>("aptfs::RequireWeaponArmedCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireWeaponTemplateCommandDef> LoadRequireWeaponTemplateCommandDef()
    {
        return LoadStaticDB<RequireWeaponTemplateCommandDef>("aptfs::RequireWeaponTemplateCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireZoneTypeCommandDef> LoadRequireZoneTypeCommandDef()
    {
        return LoadStaticDB<RequireZoneTypeCommandDef>("aptfs::RequireZoneTypeCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequireDamageTypeCommandDef> LoadRequireDamageTypeCommandDef()
    {
        return LoadStaticDB<RequireDamageTypeCommandDef>("apt::RequireDamageTypeCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TimeDurationCommandDef> LoadTimeDurationCommandDef()
    {
        return LoadStaticDB<TimeDurationCommandDef>("apt::TimeDurationCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, AirborneDurationCommandDef> LoadAirborneDurationCommandDef()
    {
        return LoadStaticDB<AirborneDurationCommandDef>("aptfs::AirborneDurationCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, ActivationDurationCommandDef> LoadActivationDurationCommandDef()
    {
        return LoadStaticDB<ActivationDurationCommandDef>("aptfs::ActivationDurationCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, ReturnCommandDef> LoadReturnCommandDef()
    {
        return LoadStaticDB<ReturnCommandDef>("apt::ReturnCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, LoadRegisterFromItemStatCommandDef> LoadLoadRegisterFromItemStatCommandDef()
    {
        return LoadStaticDB<LoadRegisterFromItemStatCommandDef>("apt::LoadRegisterFromItemStatCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, LoadRegisterFromBonusCommandDef> LoadLoadRegisterFromBonusCommandDef()
    {
        return LoadStaticDB<LoadRegisterFromBonusCommandDef>("apt::LoadRegisterFromBonusCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, LoadRegisterFromDamageCommandDef> LoadLoadRegisterFromDamageCommandDef()
    {
        return LoadStaticDB<LoadRegisterFromDamageCommandDef>("apt::LoadRegisterFromDamageCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, LoadRegisterFromLevelCommandDef> LoadLoadRegisterFromLevelCommandDef()
    {
        return LoadStaticDB<LoadRegisterFromLevelCommandDef>("apt::LoadRegisterFromLevelCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, LoadRegisterFromModulePowerCommandDef> LoadLoadRegisterFromModulePowerCommandDef()
    {
        return LoadStaticDB<LoadRegisterFromModulePowerCommandDef>("apt::LoadRegisterFromModulePowerCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, LoadRegisterFromNamedVarCommandDef> LoadLoadRegisterFromNamedVarCommandDef()
    {
        return LoadStaticDB<LoadRegisterFromNamedVarCommandDef>("apt::LoadRegisterFromNamedVarCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, LoadRegisterFromResourceCommandDef> LoadLoadRegisterFromResourceCommandDef()
    {
        return LoadStaticDB<LoadRegisterFromResourceCommandDef>("apt::LoadRegisterFromResourceCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, LoadRegisterFromStatCommandDef> LoadLoadRegisterFromStatCommandDef()
    {
        return LoadStaticDB<LoadRegisterFromStatCommandDef>("apt::LoadRegisterFromStatCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RegisterComparisonCommandDef> LoadRegisterComparisonCommandDef()
    {
        return LoadStaticDB<RegisterComparisonCommandDef>("apt::RegisterComparisonCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RegisterRandomCommandDef> LoadRegisterRandomCommandDef()
    {
        return LoadStaticDB<RegisterRandomCommandDef>("apt::RegisterRandomCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, SetRegisterCommandDef> LoadSetRegisterCommandDef()
    {
        return LoadStaticDB<SetRegisterCommandDef>("apt::SetRegisterCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, NamedVariableAssignCommandDef> LoadNamedVariableAssignCommandDef()
    {
        return LoadStaticDB<NamedVariableAssignCommandDef>("apt::NamedVariableAssignCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<ushort, NamedVarTypes> LoadNamedVarTypes()
    {
        return LoadStaticDB<NamedVarTypes>("apt::NamedVarTypes")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, NamedVarConstants> LoadNamedVarConstants()
    {
        return LoadStaticDB<NamedVarConstants>("apt::NamedVarConstants")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, InflictCooldownCommandDef> LoadInflictCooldownCommandDef()
    {
        return LoadStaticDB<InflictCooldownCommandDef>("apt::InflictCooldownCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, InteractionTypeCommandDef> LoadInteractionTypeCommandDef()
    {
        return LoadStaticDB<InteractionTypeCommandDef>("aptfs::InteractionTypeCommandDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<byte, VehicleClass> LoadVehicleClass()
    {
        return LoadStaticDB<VehicleClass>("vcs::VehicleClass")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<ushort, VehicleInfo> LoadVehicleInfo()
    {
        return LoadStaticDB<VehicleInfo>("vcs::VehicleInfo")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<ushort, Dictionary<uint, BaseComponentDef>> LoadBaseComponentDef()
    {
        return LoadStaticDB<BaseComponentDef>("vcs::BaseComponentDef")
        .GroupBy(row => row.VehicleId)
        .ToDictionary(group => group.Key, group => group.ToDictionary(row => row.Id, row => row));
    }

    public Dictionary<uint, ScopingComponentDef> LoadScopingComponentDef()
    {
        return LoadStaticDB<ScopingComponentDef>("vcs::ScopingComponentDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, DriverComponentDef> LoadDriverComponentDef()
    {
        return LoadStaticDB<DriverComponentDef>("vcs::DriverComponentDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, PassengerComponentDef> LoadPassengerComponentDef()
    {
        return LoadStaticDB<PassengerComponentDef>("vcs::PassengerComponentDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, AbilityComponentDef> LoadAbilityComponentDef()
    {
        return LoadStaticDB<AbilityComponentDef>("vcs::AbilityComponentDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, DamageComponentDef> LoadDamageComponentDef()
    {
        return LoadStaticDB<DamageComponentDef>("vcs::DamageComponentDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, StatusEffectComponentDef> LoadStatusEffectComponentDef()
    {
        return LoadStaticDB<StatusEffectComponentDef>("vcs::StatusEffectComponentDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TurretComponentDef> LoadTurretComponentDef()
    {
        return LoadStaticDB<TurretComponentDef>("vcs::TurretComponentDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, DeployableComponentDef> LoadDeployableComponentDef()
    {
        return LoadStaticDB<DeployableComponentDef>("vcs::DeployableComponentDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, SpawnPointComponentDef> LoadSpawnPointComponentDef()
    {
        return LoadStaticDB<SpawnPointComponentDef>("vcs::SpawnPointComponentDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, HullSegmentDef> LoadHullSegmentDef()
    {
        return LoadStaticDB<HullSegmentDef>("vcs::HullSegmentDef")
        .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetSingleCommandDef> LoadTargetSingleCommandDef()
    {
        return LoadStaticDB<TargetSingleCommandDef>("apt::TargetSingleCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TimeCooldownCommandDef> LoadTimeCooldownCommandDef()
    {
        return LoadStaticDB<TimeCooldownCommandDef>("apt::TimeCooldownCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TimedActivationCommandDef> LoadTimedActivationCommandDef()
    {
        return LoadStaticDB<TimedActivationCommandDef>("apt::TimedActivationCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, PassiveInitiationCommandDef> LoadPassiveInitiationCommandDef()
    {
        return LoadStaticDB<PassiveInitiationCommandDef>("apt::PassiveInitiationCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetInteractivesCommandDef> LoadTargetInteractivesCommandDef()
    {
        return LoadStaticDB<TargetInteractivesCommandDef>("aptfs::TargetInteractivesCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, ImpactMarkInteractivesCommandDef> LoadImpactMarkInteractivesCommandDef()
    {
        return LoadStaticDB<ImpactMarkInteractivesCommandDef>("aptfs::ImpactMarkInteractivesCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetPreviousCommandDef> LoadTargetPreviousCommandDef()
    {
        return LoadStaticDB<TargetPreviousCommandDef>("apt::TargetPreviousCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, HasTargetsDurationCommandDef> LoadHasTargetsDurationCommandDef()
    {
        return LoadStaticDB<HasTargetsDurationCommandDef>("aptfs::HasTargetsDurationCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, UpdateYieldCommandDef> LoadUpdateYieldCommandDef()
    {
        return LoadStaticDB<UpdateYieldCommandDef>("apt::UpdateYieldCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RopePullCommandDef> LoadRopePullCommandDef()
    {
        return LoadStaticDB<RopePullCommandDef>("aptfs::RopePullCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, SetTargetOffsetCommandDef> LoadSetTargetOffsetCommandDef()
    {
        return LoadStaticDB<SetTargetOffsetCommandDef>("aptfs::SetTargetOffsetCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, HealDamageCommandDef> LoadHealDamageCommandDef()
    {
        return LoadStaticDB<HealDamageCommandDef>("aptfs::HealDamageCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, BullrushCommandDef> LoadBullrushCommandDef()
    {
        return LoadStaticDB<BullrushCommandDef>("aptfs::BullrushCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, EnergyToDamageCommandDef> LoadEnergyToDamageCommandDef()
    {
        return LoadStaticDB<EnergyToDamageCommandDef>("aptfs::EnergyToDamageCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, BattleFrameDurationCommandDef> LoadBattleFrameDurationCommandDef()
    {
        return LoadStaticDB<BattleFrameDurationCommandDef>("aptfs::BattleFrameDurationCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, ShootingDurationCommandDef> LoadShootingDurationCommandDef()
    {
        return LoadStaticDB<ShootingDurationCommandDef>("aptfs::ShootingDurationCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, SwitchWeaponCommandDef> LoadSwitchWeaponCommandDef()
    {
        return LoadStaticDB<SwitchWeaponCommandDef>("aptfs::SwitchWeaponCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, StatRequirementCommandDef> LoadStatRequirementCommandDef()
    {
        return LoadStaticDB<StatRequirementCommandDef>("aptfs::StatRequirementCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, ConsumeEnergyCommandDef> LoadConsumeEnergyCommandDef()
    {
        return LoadStaticDB<ConsumeEnergyCommandDef>("aptfs::ConsumeEnergyCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetClassTypeCommandDef> LoadTargetClassTypeCommandDef()
    {
        return LoadStaticDB<TargetClassTypeCommandDef>("aptfs::TargetClassTypeCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetDifferenceCommandDef> LoadTargetDifferenceCommandDef()
    {
        return LoadStaticDB<TargetDifferenceCommandDef>("apt::TargetDifferenceCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, ClimbLedgeCommandDef> LoadClimbLedgeCommandDef()
    {
        return LoadStaticDB<ClimbLedgeCommandDef>("aptfs::ClimbLedgeCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, AimRangeDurationCommandDef> LoadAimRangeDurationCommandDef()
    {
        return LoadStaticDB<AimRangeDurationCommandDef>("apt::AimRangeDurationCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, CopyInitiationPositionCommandDef> LoadCopyInitiationPositionCommandDef()
    {
        return LoadStaticDB<CopyInitiationPositionCommandDef>("aptfs::CopyInitiationPositionCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, SlotAmmoCommandDef> LoadSlotAmmoCommandDef()
    {
        return LoadStaticDB<SlotAmmoCommandDef>("aptfs::SlotAmmoCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, AddPhysicsCommandDef> LoadAddPhysicsCommandDef()
    {
        return LoadStaticDB<AddPhysicsCommandDef>("aptfs::AddPhysicsCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetCurrentVehicleCommandDef> LoadTargetCurrentVehicleCommandDef()
    {
        return LoadStaticDB<TargetCurrentVehicleCommandDef>("aptfs::TargetCurrentVehicleCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetPassengersCommandDef> LoadTargetPassengersCommandDef()
    {
        return LoadStaticDB<TargetPassengersCommandDef>("aptfs::TargetPassengersCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetSquadmatesCommandDef> LoadTargetSquadmatesCommandDef()
    {
        return LoadStaticDB<TargetSquadmatesCommandDef>("aptfs::TargetSquadmatesCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetTrimCommandDef> LoadTargetTrimCommandDef()
    {
        return LoadStaticDB<TargetTrimCommandDef>("apt::TargetTrimCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, SetWeaponDamageCommandDef> LoadSetWeaponDamageCommandDef()
    {
        return LoadStaticDB<SetWeaponDamageCommandDef>("aptfs::SetWeaponDamageCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, ConsumeEnergyOverTimeCommandDef> LoadConsumeEnergyOverTimeCommandDef()
    {
        return LoadStaticDB<ConsumeEnergyOverTimeCommandDef>("aptfs::ConsumeEnergyOverTimeCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RequestAbilitySelectionCommandDef> LoadRequestAbilitySelectionCommandDef()
    {
        return LoadStaticDB<RequestAbilitySelectionCommandDef>("aptfs::RequestAbilitySelectionCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, BonusGreaterThanCommandDef> LoadBonusGreaterThanCommandDef()
    {
        return LoadStaticDB<BonusGreaterThanCommandDef>("apt::BonusGreaterThanCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, BombardmentCommandDef> LoadBombardmentCommandDef()
    {
        return LoadStaticDB<BombardmentCommandDef>("aptfs::BombardmentCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, SetProjectileTargetCommandDef> LoadSetProjectileTargetCommandDef()
    {
        return LoadStaticDB<SetProjectileTargetCommandDef>("aptfs::SetProjectileTargetCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, UpdateWaitCommandDef> LoadUpdateWaitCommandDef()
    {
        return LoadStaticDB<UpdateWaitCommandDef>("apt::UpdateWaitCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, PushRegisterCommandDef> LoadPushRegisterCommandDef()
    {
        return LoadStaticDB<PushRegisterCommandDef>("apt::PushRegisterCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, PopRegisterCommandDef> LoadPopRegisterCommandDef()
    {
        return LoadStaticDB<PopRegisterCommandDef>("apt::PopRegisterCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, PeekRegisterCommandDef> LoadPeekRegisterCommandDef()
    {
        return LoadStaticDB<PeekRegisterCommandDef>("apt::PeekRegisterCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, MovementSlideCommandDef> LoadMovementSlideCommandDef()
    {
        return LoadStaticDB<MovementSlideCommandDef>("aptfs::MovementSlideCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetFromStatusEffectCommandDef> LoadTargetFromStatusEffectCommandDef()
    {
        return LoadStaticDB<TargetFromStatusEffectCommandDef>("aptfs::TargetFromStatusEffectCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetByDamageResponseCommandDef> LoadTargetByDamageResponseCommandDef()
    {
        return LoadStaticDB<TargetByDamageResponseCommandDef>("aptfs::TargetByDamageResponseCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, ForcedMovementDurationCommandDef> LoadForcedMovementDurationCommandDef()
    {
        return LoadStaticDB<ForcedMovementDurationCommandDef>("aptfs::ForcedMovementDurationCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, FireUiEventCommandDef> LoadFireUiEventCommandDef()
    {
        return LoadStaticDB<FireUiEventCommandDef>("aptfs::FireUiEventCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, UiNamedVariableCommandDef> LoadUiNamedVariableCommandDef()
    {
        return LoadStaticDB<UiNamedVariableCommandDef>("aptfs::UiNamedVariableCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, DetonateProjectilesCommandDef> LoadDetonateProjectilesCommandDef()
    {
        return LoadStaticDB<DetonateProjectilesCommandDef>("aptfs::DetonateProjectilesCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, SetWeaponDamageTypeCommandDef> LoadSetWeaponDamageTypeCommandDef()
    {
        return LoadStaticDB<SetWeaponDamageTypeCommandDef>("aptfs::SetWeaponDamageTypeCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetFilterMovestateCommandDef> LoadTargetFilterMovestateCommandDef()
    {
        return LoadStaticDB<TargetFilterMovestateCommandDef>("aptfs::TargetFilterMovestateCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetByHostilityCommandDef> LoadTargetByHostilityCommandDef()
    {
        return LoadStaticDB<TargetByHostilityCommandDef>("aptfs::TargetByHostilityCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, ConsumeSuperChargeCommandDef> LoadConsumeSuperChargeCommandDef()
    {
        return LoadStaticDB<ConsumeSuperChargeCommandDef>("aptfs::ConsumeSuperChargeCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetByHealthCommandDef> LoadTargetByHealthCommandDef()
    {
        return LoadStaticDB<TargetByHealthCommandDef>("aptfs::TargetByHealthCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RegisterMovementEffectCommandDef> LoadRegisterMovementEffectCommandDef()
    {
        return LoadStaticDB<RegisterMovementEffectCommandDef>("aptfs::RegisterMovementEffectCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, UpdateWaitAndFireOnceCommandDef> LoadUpdateWaitAndFireOnceCommandDef()
    {
        return LoadStaticDB<UpdateWaitAndFireOnceCommandDef>("apt::UpdateWaitAndFireOnceCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, ApplyAmmoRiderCommandDef> LoadApplyAmmoRiderCommandDef()
    {
        return LoadStaticDB<ApplyAmmoRiderCommandDef>("aptfs::ApplyAmmoRiderCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetFilterByRangeCommandDef> LoadTargetFilterByRangeCommandDef()
    {
        return LoadStaticDB<TargetFilterByRangeCommandDef>("aptfs::TargetFilterByRangeCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, OverrideCollisionCommandDef> LoadOverrideCollisionCommandDef()
    {
        return LoadStaticDB<OverrideCollisionCommandDef>("aptfs::OverrideCollisionCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RegisterLoadScaleCommandDef> LoadRegisterLoadScaleCommandDef()
    {
        return LoadStaticDB<RegisterLoadScaleCommandDef>("apt::RegisterLoadScaleCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, MovementFacingCommandDef> LoadMovementFacingCommandDef()
    {
        return LoadStaticDB<MovementFacingCommandDef>("aptfs::MovementFacingCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TargetFilterBySinAcquiredCommandDef> LoadTargetFilterBySinAcquiredCommandDef()
    {
        return LoadStaticDB<TargetFilterBySinAcquiredCommandDef>("aptfs::TargetFilterBySinAcquiredCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, MovementTetherCommandDef> LoadMovementTetherCommandDef()
    {
        return LoadStaticDB<MovementTetherCommandDef>("aptfs::MovementTetherCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RegisterLoadFromWeaponCommandDef> LoadRegisterLoadFromWeaponCommandDef()
    {
        return LoadStaticDB<RegisterLoadFromWeaponCommandDef>("aptfs::RegisterLoadFromWeaponCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, ApplyClientStatusEffectCommandDef> LoadApplyClientStatusEffectCommandDef()
    {
        return LoadStaticDB<ApplyClientStatusEffectCommandDef>("aptfs::ApplyClientStatusEffectCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, RemoveClientStatusEffectCommandDef> LoadRemoveClientStatusEffectCommandDef()
    {
        return LoadStaticDB<RemoveClientStatusEffectCommandDef>("aptfs::RemoveClientStatusEffectCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, DisableChatBubbleCommandDef> LoadDisableChatBubbleCommandDef()
    {
        return LoadStaticDB<DisableChatBubbleCommandDef>("aptfs::DisableChatBubbleCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, DisableHealthAndIconCommandDef> LoadDisableHealthAndIconCommandDef()
    {
        return LoadStaticDB<DisableHealthAndIconCommandDef>("aptfs::DisableHealthAndIconCommandDef")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, Weapons> LoadWeapons()
    {
        return LoadStaticDB<Weapons>("dbitems::Weapons")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, WeaponTemplates> LoadWeaponTemplates()
    {
        return LoadStaticDB<WeaponTemplates>("dbitems::WeaponTemplates")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, WeaponTemplateModifiers> LoadWeaponTemplateModifiers()
    {
        return LoadStaticDB<WeaponTemplateModifiers>("dbitems::WeaponTemplateModifiers")
            .ToDictionary(row => row.WeaponId);
    }

    public Dictionary<uint, List<ItemModuleSlots>> LoadItemModuleSlots()
    {
        return LoadStaticDB<ItemModuleSlots>("dbitems::ItemModuleSlots")
            .GroupBy(row => row.ItemId)
            .ToDictionary(g => g.Key, g => g.OrderBy(row => row.SlotIndex).ToList());
    }

    public Dictionary<uint, TierRecord> LoadTier()
    {
        return LoadStaticDB<TierRecord>("dbitems::Tier")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, List<WeaponSlot>> LoadWeaponSlot()
    {
        return LoadStaticDB<WeaponSlot>("dbitems::WeaponSlot")
            .GroupBy(row => row.WeaponId)
            .ToDictionary(g => g.Key, g => g.ToList());
    }

    public Dictionary<uint, WeaponScope> LoadWeaponScope()
    {
        return LoadStaticDB<WeaponScope>("dbitems::WeaponScope")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, WeaponUnderbarrel> LoadWeaponUnderbarrel()
    {
        return LoadStaticDB<WeaponUnderbarrel>("dbitems::WeaponUnderbarrel")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, Ammo> LoadAmmo()
    {
        return LoadStaticDB<Ammo>("dbitems::Ammo")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, LevelBand> LoadLevelBand()
    {
        return LoadStaticDB<LevelBand>("dbitems::LevelBand")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, LootTable> LoadLootTable()
    {
        return LoadStaticDB<LootTable>("dbitems::LootTable")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, List<LootTableItemDist>> LoadLootTableItemDist()
    {
        return LoadStaticDB<LootTableItemDist>("dbitems::LootTableItemDist")
            .GroupBy(row => (uint)row.LootTableId)
            .ToDictionary(group => group.Key, group => group.ToList());
    }

    public Dictionary<uint, List<LootTableSubTableDist>> LoadLootTableSubTableDist()
    {
        return LoadStaticDB<LootTableSubTableDist>("dbitems::LootTableSubTableDist")
            .GroupBy(row => (uint)row.LootTableId)
            .ToDictionary(group => group.Key, group => group.ToList());
    }

    public Dictionary<uint, List<LootTableDistRequirements>> LoadLootTableDistRequirements()
    {
        return LoadStaticDB<LootTableDistRequirements>("dbitems::LootTableDistRequirements")
            .GroupBy(row => row.LootTableDistId)
            .ToDictionary(group => group.Key, group => group.ToList());
    }

    public Dictionary<uint, ZoneRecord> LoadZoneRecord()
    {
        return LoadStaticDB<ZoneRecord>("dbzonemetadata::ZoneRecord")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, ResourceNodeBeacon> LoadResourceNodeBeacon()
    {
        return LoadStaticDB<ResourceNodeBeacon>("dbitems::ResourceNodeBeacon")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<KeyValuePair<uint, uint>, LevelCategoryScalars> LoadLevelCategoryScalars()
    {
        return LoadStaticDB<LevelCategoryScalars>("dbitems::LevelCategoryScalars")
            .GroupBy(row => new KeyValuePair<uint, uint>(row.AttributeCategory, row.Level))
            .ToDictionary(group => group.Key, group => group.First());
    }

    public Dictionary<KeyValuePair<uint, uint>, LevelItemAttributes> LoadLevelItemAttributes()
    {
        return LoadStaticDB<LevelItemAttributes>("dbitems::LevelItemAttributes")
            .GroupBy(row => new KeyValuePair<uint, uint>(row.AttributeId, row.Level))
            .ToDictionary(group => group.Key, group => group.First());
    }

    public Dictionary<uint, FrameProgressionLevel> LoadFrameProgressionLevel()
    {
        return LoadStaticDB<FrameProgressionLevel>("dbitems::FrameProgressionLevel")
               .GroupBy(row => row.Level)
               .ToDictionary(group => group.Key, group => group.First());
    }

    public Dictionary<uint, Blueprints> LoadBlueprints()
    {
        return LoadStaticDB<Blueprints>("dbitems::Blueprints")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, List<Blueprint_Items>> LoadBlueprintItems()
    {
        return LoadStaticDB<Blueprint_Items>("dbitems::Blueprint_Items")
        .GroupBy(row => row.BlueprintId)
        .ToDictionary(group => group.Key, group => group.ToList());
    }

    public Dictionary<uint, PhysicsMaterial> LoadPhysicsMaterial()
    {
        return LoadStaticDB<PhysicsMaterial>("dbphysicsmaterials::PhysicsMaterial")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<byte, DamageType> LoadDamageType()
    {
        return LoadStaticDB<DamageType>("dbcharacter::DamageType")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<byte, DamageResponse> LoadDamageResponse()
    {
        return LoadStaticDB<DamageResponse>("dbcharacter::DamageResponse")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, DamageResponseDamageType> LoadDamageResponseDamageType()
    {
        return LoadStaticDB<DamageResponseDamageType>("dbcharacter::DamageResponseDamageType")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, TinyObject> LoadTinyObject()
    {
        return LoadStaticDB<TinyObject>("dbcharacter::TinyObject")
            .ToDictionary(row => row.Id);
    }

    public Dictionary<uint, PoseType> LoadPoseType()
    {
        return LoadStaticDB<PoseType>("dbcharacter::PoseType")
            .ToDictionary(row => row.PoseId);
    }

    public Dictionary<uint, CharInfo> LoadCharInfo()
    {
        return LoadStaticDB<CharInfo>("dbcharacter::CharInfo")
            .ToDictionary(row => row.Id);
    }

    private static T[] LoadStaticDB<T>(string tableName)
    where T : class, new()
    {
        HashSet<string> warningsSet = [];

        StaticDBView.Table table = _sdb.GetTableByName(tableName);
        var list = new List<T>();
        var properties = typeof(T).GetProperties()
            .Select(propInfo =>
                    {
                        var convertedName = _policy.ConvertName(propInfo.Name);
                        var index = table.GetColumnIndexByName(convertedName);

                        if (index == -1 && _manualNameConversions.TryGetValue(propInfo.Name, out var value))
                        {
                            index = table.GetColumnIndexByName(value);
                        }

                        if (index == -1)
                        {
                            index = table.GetColumnIndexByName(propInfo.Name);
                        }

                        return new { PropInfo = propInfo, ConvertedName = convertedName, Index = index, };
                    }).ToList();

        foreach (StaticDBView.Row row in table)
        {
            T entry = new T();
            foreach (var prop in properties)
            {
                try
                {
                    if (prop.Index != -1)
                    {
                        prop.PropInfo.SetValue(entry, row.GetValue(prop.Index), null);
                    }
                    else
                    {
                        warningsSet.Add($"Could not find column for {prop.PropInfo.Name} (converted to {prop.ConvertedName}) in {tableName}");
                    }
                }
                catch (Exception ex)
                {
                    _logger.Error("Exception when loading {tableName}, {PropName}: {Message}", tableName, prop.PropInfo.Name, ex.Message);
                }
            }

            list.Add(entry);
        }

        foreach (string text in warningsSet)
        {
            _logger.Warning(text);
        }

        return [.. list];
    }
}