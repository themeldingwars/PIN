using System.Collections.Generic;
using System.Linq;
using GameServer.Entities;
using GameServer.Entities.Character;

namespace GameServer.Systems.Encounters;

/// <summary>
///     The entities an encounter spawned, by group, so a restart or its end removes every one of them. An NPC counts
///     while it's alive, anything else while it's in the shard.
/// </summary>
public sealed class EncounterEntities
{
    private readonly IShard _shard;
    private readonly List<(string Group, IEntity Entity)> _entities = [];

    public EncounterEntities(IShard shard)
    {
        _shard = shard;
    }

    /// <summary>Keeps track of the entity and returns it, null passes through.</summary>
    public T Add<T>(string group, T entity)
        where T : class, IEntity
    {
        if (entity != null)
        {
            _entities.Add((group, entity));
        }

        return entity;
    }

    public IReadOnlyList<T> Get<T>(string group)
        where T : class, IEntity
    {
        Prune();
        return _entities.Where(e => e.Group == group && Counts(e.Entity)).Select(e => e.Entity).OfType<T>().ToList();
    }

    public int Count(string group)
    {
        Prune();
        return _entities.Count(e => e.Group == group && Counts(e.Entity));
    }

    public bool Counts(IEntity entity)
    {
        return entity != null && _shard.Entities.ContainsKey(entity.EntityId) && entity is not CharacterEntity { IsAlive: false };
    }

    /// <summary>Removes the entity from the shard, a dead NPC's corpse too.</summary>
    public void Remove(IEntity entity)
    {
        if (entity == null)
        {
            return;
        }

        _entities.RemoveAll(e => e.Entity == entity);
        if (_shard.Entities.ContainsKey(entity.EntityId))
        {
            _shard.EntityMan.Remove(entity);
        }
    }

    public void Remove(string group)
    {
        foreach (var (_, entity) in _entities.Where(e => e.Group == group).ToList())
        {
            Remove(entity);
        }
    }

    public void Clear()
    {
        foreach (var (_, entity) in _entities.ToList())
        {
            Remove(entity);
        }

        _entities.Clear();
    }

    // Whatever left the shard on its own is forgotten, corpses stay until they're removed
    private void Prune()
    {
        _entities.RemoveAll(e => !_shard.Entities.ContainsKey(e.Entity.EntityId));
    }
}
