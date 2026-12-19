#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using AeroMessages.GSS.Character;
using GameServer.Entities.Character;
using GameServer.StaticDB;
using GameServer.Systems.Ai.Behavior;
using GameServer.Systems.Aptitude;
using Serilog;

namespace GameServer.Systems.Ai;

/// <summary>
///     Keeps track of the cosmetic pets players summon with their pet items, and despawns them when they are no longer
///     wanted. The 1962 data does most of this itself: a pet item toggles an effect on the owner whose apply chain spawns
///     the pet and puts a lifetime effect on it, and that lifetime effect destroys the pet once the owner is gone or the
///     pet got the dismiss marker (effect 2761). About half the pets have no such lifetime effect in the client data
///     (their part lived only on the original server), so this service backs every pet up: a pet goes away when
///     - its owner leaves the shard (logout, zone change),
///     - the owner effect that spawned it ends (the item was used again), or
///     - it carries the dismiss marker,
///     the last two after a short grace so the data's own remove chain (with its despawn effect) can run first.
///     It also has pets answer emotes: when a player emotes near a pet whose model can play that emote, the pet turns to
///     them and does it back (see <see cref="OnEmote" />), and keeps the Merch's mood in step with its owner's crystite
///     (see <see cref="MerchMood" />).
/// </summary>
public sealed class PetService
{
    /// <summary>The marker every pet item applies to its owner's NPCs before summoning; pets end on it.</summary>
    public const uint DismissEffectId = 2761;

    private const ulong _graceMs = 750;

    // Emote answers, from replay46 (a player waved among four pets, then blew a kiss): pets up to ~6 m from the
    // player answered, ones 7.6 m and further did not; each answered 0.9-1.4 s after the player's emote.
    private const float _emoteReactRange = 7f;
    private const float _emoteReactHeight = 3f;
    private const int _emoteReactMinMs = 800;
    private const int _emoteReactMaxMs = 1400;
    private const float _emoteLookSeconds = 3f;

    // A pet still walking when its answer is due answers once it stops, unless that takes longer than this.
    private const ulong _emoteWaitMs = 3000;

    // A pet keeps copying a looping emote (dance, salute) for as long as its emoter keeps it up and stands still
    // (slower than _emoteStillSpeed), with no time limit: in the 1962 replays such answers ran up to ~39 s and always
    // ended ~0.1-0.25 s after the emoter's. A one-shot (roar, wave) ends by itself, and the emoter's emote id stays set
    // until they move, so the pet only stays put for about the clip's length (see PetEmoteHolds).

    // Once an answer ends the pet looks away and strolls again after this pause (seconds).
    private const float _afterAnswerMinPause = 0.4f;
    private const float _afterAnswerMaxPause = 1.2f;
    private const float _emoteStillSpeed = 0.5f;

    // The most common player voice sets of each sex in the 1962 replays.
    private const uint _defaultFemaleVoice = 1004;
    private const uint _defaultMaleVoice = 1167;

    // The 9 Tailed Fox pet (item 143819) is the one pet monster with neither a behavior nor a behavior instance id.
    private const uint _nineTailedFoxMonster = 3250;

    private readonly IShard _shard;
    private readonly ILogger _logger;
    private readonly Dictionary<ulong, PetRecord> _pets = [];
    private readonly List<ulong> _drop = [];
    private readonly Dictionary<ulong, EmoteReaction> _reactions = [];
    private readonly List<ulong> _reacted = [];
    private PetAnimations? _animations;

    public PetService(IShard shard)
    {
        _shard = shard;
        _logger = Log.Logger.ForContext<PetService>();
    }

    public int Count => _pets.Count;

    /// <summary>Every live pet with its owner's entity id.</summary>
    public IEnumerable<(CharacterEntity Pet, ulong OwnerId)> All => _pets.Values.Select(record => (record.Pet, record.OwnerId));

    /// <summary>What pet models are animated for (emotes, gait speeds), read from the assetdb on first use.</summary>
    public PetAnimations Animations => _animations ??= new PetAnimations(_shard.Settings.AssetDBPath);

    /// <summary>True when the monster's base behavior is a pet behavior (PlayerPet, PassivePet, the pet instance ids...).</summary>
    /// <param name="monsterId">The dbcharacter::Monster id.</param>
    /// <returns>Whether the monster is a pet.</returns>
    public static bool IsPetMonster(uint monsterId)
    {
        if (monsterId == _nineTailedFoxMonster)
        {
            return true;
        }

        var monster = SDBInterface.GetMonster(monsterId);
        if (monster == null)
        {
            return false;
        }

        var resolved = BehaviorInstanceMap.Resolve(monster.Behavior, monster.BehaviorInstanceId);
        return BehaviorResolver.Classify(resolved.Name) == BehaviorStyle.Pet;
    }

    /// <summary>
    ///     The voice set a pet speaks (and makes its emote sounds) with. Some pets' data pair a model of one sex with a
    ///     voice set of the other (the female Aero, Mourningstar and Chosen holograms all have the male hologram set 1166,
    ///     the only one of its group), so they sounded male. The 1962 server gave such a pet its owner's voice set (the
    ///     female Strike Force One Arsenal, data voice 1050 (male), went out with female player voices 1033 and 1004);
    ///     a pet whose owner's voice is of the other sex too gets the most common player voice of its own.
    /// </summary>
    /// <param name="sex">The pet model's sex, 'F' or 'M'.</param>
    /// <param name="voiceSet">The voice set from the monster data.</param>
    /// <param name="owner">The pet's owner.</param>
    /// <returns>The voice set to send.</returns>
    public static uint VoiceFor(char sex, uint voiceSet, CharacterEntity owner)
    {
        var female = sex == 'F';
        if (SDBInterface.GetVoiceSet(voiceSet) is not { } own || (own.Sex == 1) == female)
        {
            return voiceSet;
        }

        var ownerVoice = owner.StaticInfo.VoiceSet;
        if (SDBInterface.GetVoiceSet(ownerVoice) is { } theirs && (theirs.Sex == 1) == female)
        {
            return ownerVoice;
        }

        return female ? _defaultFemaleVoice : _defaultMaleVoice;
    }

    /// <summary>
    ///     The effect on <paramref name="owner" /> whose chain is running in <paramref name="context" />, i.e. the toggle
    ///     effect a pet item put on its owner, or null when the context is not an effect of the owner's.
    /// </summary>
    /// <param name="owner">The pet's owner.</param>
    /// <param name="context">The context of the chain that spawns the pet.</param>
    /// <returns>The owner's effect, or null.</returns>
    public static EffectState? FindSourceEffect(CharacterEntity owner, Context context)
    {
        if (!context.IsEffectContext || !ReferenceEquals(context.Self, owner))
        {
            return null;
        }

        var effects = owner.GetActiveEffects();
        return effects.FirstOrDefault(state => state != null && ReferenceEquals(state.Context, context))
               ?? effects.FirstOrDefault(state => state?.Context != null && state.Context.IsEffectContext && state.Context.ExecutionId == context.ExecutionId);
    }

    /// <summary>
    ///     Registers a freshly spawned pet and puts it into pet follow mode behind its owner.
    /// </summary>
    /// <param name="pet">The pet.</param>
    /// <param name="owner">Its owner.</param>
    /// <param name="source">The owner effect that spawned the pet, if any; the pet goes away when it ends.</param>
    public void Register(CharacterEntity pet, CharacterEntity owner, EffectState? source)
    {
        _pets[pet.EntityId] = new PetRecord(pet, owner.EntityId, source)
        {
            MoodCheckAt = pet.StaticInfo.CharacterTypeId == MerchMood.MerchMonsterId ? _shard.CurrentTimeLong + MerchMood.FirstCheckMs : 0,
        };
        if (pet.NpcMovement is { } comp)
        {
            var combat = comp.Behavior.OffensiveResolved != null;
            _shard.AI.PetFollow(pet, owner.EntityId, PetFollowSettings.For(comp.Behavior), passive: !combat);
        }

        _logger.Debug("[Pet] {Pet} registered for owner {Owner} (source effect {Effect})", pet, owner, source?.Effect?.Id ?? 0);
    }

    /// <summary>The live pets <paramref name="ownerId" /> owns.</summary>
    /// <param name="ownerId">The owner's entity id.</param>
    /// <returns>The owner's pets.</returns>
    public IEnumerable<CharacterEntity> PetsOf(ulong ownerId)
    {
        return _pets.Values.Where(record => record.OwnerId == ownerId).Select(record => record.Pet);
    }

    public bool IsPet(ulong entityId) => _pets.ContainsKey(entityId);

    /// <summary>
    ///     A character emoted: every pet near it whose model has that emote stops (a strolling pet halts), turns to it
    ///     and, a moment later, does the same emote, like the 1962 pets answering a wave. Pets that cannot play the emote
    ///     ignore it. When the character stops emoting (emote 0), the pets copying it stop too.
    /// </summary>
    /// <param name="emoter">The character that emoted (a player).</param>
    /// <param name="emoteId">The dbcharacter::EmoteRecord id, or 0 when the character stopped emoting.</param>
    /// <returns>How many pets will answer (or stop).</returns>
    public int OnEmote(CharacterEntity emoter, uint emoteId)
    {
        if (_pets.Count == 0)
        {
            return 0;
        }

        if (emoteId == 0)
        {
            return StopAnswering(emoter.EntityId);
        }

        var now = _shard.CurrentTimeLong;
        var answering = 0;
        foreach (var (id, record) in _pets)
        {
            var pet = record.Pet;
            if (ReferenceEquals(pet, emoter) || !pet.IsAlive || pet.NpcMovement is not { HasPetFollow: true } comp)
            {
                continue;
            }

            var offset = pet.Position - emoter.Position;
            if ((offset.X * offset.X) + (offset.Y * offset.Y) > _emoteReactRange * _emoteReactRange || MathF.Abs(offset.Z) > _emoteReactHeight)
            {
                continue;
            }

            if (!Animations.CanPlay(pet.StaticInfo.CharacterTypeId, emoteId))
            {
                continue;
            }

            // A pet on a stroll stops where it is to answer; one walking up to its owner answers once it arrives.
            if (comp.PetWandering && comp.IsMoving)
            {
                _shard.AI.Stop(pet);
            }

            var delay = Random.Shared.Next(_emoteReactMinMs, _emoteReactMaxMs + 1);
            _reactions[id] = new EmoteReaction((ushort)emoteId, emoter.EntityId, now + (ulong)delay, now + (ulong)delay + _emoteWaitMs);
            comp.SetPetLook(emoter.EntityId, (delay / 1000f) + _emoteLookSeconds);
            answering++;
        }

        if (answering > 0)
        {
            _logger.Debug("[Pet] {Count} pets answer emote {Emote} of {Emoter}", answering, emoteId, emoter);
        }

        return answering;
    }

    public void Tick(ulong now)
    {
        if (_pets.Count == 0)
        {
            _reactions.Clear();
            return;
        }

        TickReactions(now);
        TickAnswering(now);
        TickMoods(now);

        _drop.Clear();
        foreach (var (id, record) in _pets)
        {
            if (!_shard.Entities.ContainsKey(id))
            {
                // Destroyed by the data (lifetime effect remove chain) or by anything else.
                _drop.Add(id);
                continue;
            }

            var reason = WhyDespawn(record);
            if (reason == null)
            {
                record.DespawnSince = 0;
                continue;
            }

            var immediate = reason == "owner left";
            if (!immediate)
            {
                if (record.DespawnSince == 0)
                {
                    record.DespawnSince = now;
                    continue;
                }

                if (now - record.DespawnSince < _graceMs)
                {
                    continue;
                }
            }

            _logger.Debug("[Pet] despawning {Pet} of {OwnerId}: {Reason}", record.Pet, record.OwnerId, reason);
            _shard.EntityMan.Remove(record.Pet);
            _drop.Add(id);
        }

        foreach (var id in _drop)
        {
            _pets.Remove(id);
        }
    }

    private void TickReactions(ulong now)
    {
        if (_reactions.Count == 0)
        {
            return;
        }

        _reacted.Clear();
        foreach (var (id, reaction) in _reactions)
        {
            if (now < reaction.Due)
            {
                continue;
            }

            if (!_pets.TryGetValue(id, out var record) || !record.Pet.IsAlive || record.Pet.NpcMovement is not { } comp)
            {
                _reacted.Add(id);
                continue;
            }

            // The client drops emotes on movement, so a pet still walking (up to its owner) answers once it stands,
            // if that's soon enough.
            if (comp.IsMoving)
            {
                if (now >= reaction.GiveUp)
                {
                    _reacted.Add(id);
                }
                else
                {
                    comp.SetPetLook(reaction.EmoterId, _emoteLookSeconds);
                }

                continue;
            }

            _reacted.Add(id);
            var petType = record.Pet.StaticInfo.CharacterTypeId;
            record.Pet.SetEmote(new EmoteData { Id = reaction.EmoteId, Time = _shard.CurrentTime });
            record.AnsweringId = reaction.EmoterId;
            record.AnsweringEmote = reaction.EmoteId;
            record.AnsweringUntil = now + (Animations.Loops(petType, reaction.EmoteId) ? ulong.MaxValue - now : PetEmoteHolds.For(petType, reaction.EmoteId));
        }

        foreach (var id in _reacted)
        {
            _reactions.Remove(id);
        }
    }

    // A pet copying an emote keeps facing the emoter and stays put (no strolls) while the emoter keeps that emote up
    // and stands still (a one-shot only for its clip's length), so a looping emote (dance) ends with the emoter's.
    private void TickAnswering(ulong now)
    {
        foreach (var record in _pets.Values)
        {
            if (record.AnsweringId == 0 || record.Pet.NpcMovement is not { } comp)
            {
                continue;
            }

            var still = _shard.Entities.TryGetValue(record.AnsweringId, out var entity) && entity is CharacterEntity emoter
                && emoter.Emote.Id == record.AnsweringEmote
                && new Vector2(emoter.Velocity.X, emoter.Velocity.Y).Length() < _emoteStillSpeed;
            if (still && now < record.AnsweringUntil && !comp.IsMoving)
            {
                comp.SetPetLook(record.AnsweringId, _emoteLookSeconds);
                continue;
            }

            if (!comp.IsMoving)
            {
                record.Pet.SetEmote(new EmoteData { Id = 0, Time = _shard.CurrentTime });
            }

            record.AnsweringId = 0;
            ReleaseAfterAnswer(comp);
        }
    }

    private void TickMoods(ulong now)
    {
        foreach (var record in _pets.Values)
        {
            if (record.MoodCheckAt == 0 || now < record.MoodCheckAt)
            {
                continue;
            }

            record.MoodCheckAt = now + MerchMood.CheckIntervalMs;
            if (!record.Pet.IsAlive
                || !_shard.Entities.TryGetValue(record.OwnerId, out var entity)
                || entity is not CharacterEntity { Player: { Inventory: { } inventory } })
            {
                continue;
            }

            var state = MerchMood.StateFor(inventory.GetResourceQuantity(CharacterEntity.CrystiteSdbId));
            if (state == record.MoodState)
            {
                continue;
            }

            var evil = MerchMood.IsEvil(state);
            var lookChanges = record.MoodState == 0 || MerchMood.IsEvil(record.MoodState) != evil;
            record.MoodState = state;
            _shard.Abilities.HandleActivateAbility(_shard, record.Pet, MerchMood.StateAbility(state));
            if (lookChanges)
            {
                _shard.Abilities.HandleActivateAbility(_shard, record.Pet, MerchMood.AppearanceAbility(evil));
            }

            _logger.Debug("[Pet] {Pet} of {OwnerId}: mood state {State}{Look}", record.Pet, record.OwnerId, state, lookChanges ? evil ? ", evil" : ", good" : string.Empty);
        }
    }

    private void ReleaseAfterAnswer(NpcMovementComponent comp)
    {
        comp.SetPetLook(0, 0f);
        comp.ResetPetWanderTimer(_afterAnswerMinPause + (Random.Shared.NextSingle() * (_afterAnswerMaxPause - _afterAnswerMinPause)));
    }

    private int StopAnswering(ulong emoterId)
    {
        var stopped = 0;
        foreach (var (id, record) in _pets)
        {
            var pending = _reactions.TryGetValue(id, out var reaction) && reaction.EmoterId == emoterId;
            if (pending)
            {
                _reactions.Remove(id);
            }

            if (record.AnsweringId == emoterId)
            {
                record.AnsweringId = 0;
                record.Pet.SetEmote(new EmoteData { Id = 0, Time = _shard.CurrentTime });
                if (record.Pet.NpcMovement is { } comp)
                {
                    ReleaseAfterAnswer(comp);
                }

                stopped++;
            }
            else if (pending)
            {
                stopped++;
            }
        }

        return stopped;
    }

    private string? WhyDespawn(PetRecord record)
    {
        if (!_shard.Entities.TryGetValue(record.OwnerId, out var ownerEntity) || ownerEntity is not CharacterEntity owner)
        {
            return "owner left";
        }

        if (record.Source != null && !owner.GetActiveEffects().Any(state => ReferenceEquals(state, record.Source)))
        {
            return "summon effect ended";
        }

        // The marker lasts only 100 ms, so remember having seen it.
        if (record.Dismissed || record.Pet.CountEffect(DismissEffectId) > 0)
        {
            record.Dismissed = true;
            return "dismissed";
        }

        return null;
    }

    private readonly record struct EmoteReaction(ushort EmoteId, ulong EmoterId, ulong Due, ulong GiveUp);

    private sealed class PetRecord(CharacterEntity pet, ulong ownerId, EffectState? source)
    {
        public CharacterEntity Pet { get; } = pet;
        public ulong OwnerId { get; } = ownerId;
        public EffectState? Source { get; } = source;
        public ulong DespawnSince { get; set; }
        public bool Dismissed { get; set; }

        // The character whose emote the pet is copying (0 when none), which emote, and until when at most.
        public ulong AnsweringId { get; set; }
        public ushort AnsweringEmote { get; set; }
        public ulong AnsweringUntil { get; set; }

        // Merch only: when to look at the owner's crystite next (0 for other pets), and the mood state shown (0 = none yet).
        public ulong MoodCheckAt { get; set; }
        public byte MoodState { get; set; }
    }
}
