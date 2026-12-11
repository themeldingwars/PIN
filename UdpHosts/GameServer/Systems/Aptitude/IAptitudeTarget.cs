using System.Collections.Generic;
using System.Numerics;
using AeroMessages.Common;
using AeroMessages.GSS;
using GameServer.Entities.Character;

namespace GameServer.Systems.Aptitude;

public interface IAptitudeTarget
{
    public ulong EntityId { get; } // From BaseEntity
    public EntityId AeroEntityId { get; } // From BaseEntity
    public IShard Shard { get; } // From BaseEntity
    public Vector3 Position { get; } // From BaseEntity
    public CharacterEntity Owner { get; }

    public List<EffectState> GetActiveEffects();
    public EffectState AddEffect(Effect effect, Context context, StatusEffectMoreData? moreData = null);
    public void ClearEffect(EffectState state);
    public void SetStatusEffect(byte index, ushort time, StatusEffectData data);
    public void ClearStatusEffect(byte index, ushort time, uint debugEffectId);
}