using GameServer.Entities;
using GameServer.StaticDB;

namespace GameServer.Systems.Aptitude;

internal static class DamageResponseMatch
{
    public const uint Any = 1;

    /// <summary>
    ///     The client's matcher resolves the
    ///     target's game object, takes its damage response off the damageable component, and requires both
    ///     the response id and the vulnerability to the damage type to clear.
    /// </summary>
    /// <param name="context">The executing context</param>
    /// <param name="target">The candidate target</param>
    /// <param name="damageResponseId">The damage response the target needs, or <see cref="Any"/></param>
    /// <param name="damageTypeId">The damage type the vulnerability is tested against, already resolved</param>
    /// <param name="vulnerableTolerance">The multiplier the vulnerability has to exceed</param>
    /// <returns>True when the target matches</returns>
    public static bool Matches(Context context, IAptitudeTarget target, uint damageResponseId, byte damageTypeId, float vulnerableTolerance)
    {
        if (target == null || !context.Shard.Entities.TryGetValue(target.EntityId, out IEntity entity) || entity == null)
        {
            // The client's GetByGUID lookup failing is a no match too.
            return false;
        }

        byte damageResponse = entity.DamageResponse;
        if (damageResponseId != Any && damageResponseId != damageResponse)
        {
            return false;
        }

        if (damageTypeId != Any)
        {
            float multiplier = SDBInterface.GetDamageResponseDamageType(damageResponse, damageTypeId) ?? 1f;
            if (multiplier <= vulnerableTolerance)
            {
                return false;
            }
        }

        return true;
    }
}
