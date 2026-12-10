using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using Serilog;

namespace GameServer.Systems.SystemEvents;

public sealed class EventBus : IEventBus
{
    private static readonly ILogger _logger = Log.ForContext<EventBus>();

    private readonly Dictionary<Type, List<Delegate>> _handlers = [];

    // Handlers run on the shard thread, but events are also enqueued from work that runs off it, such as a
    // login fetching its character data, so the queue itself has to survive more than one writer.
    private readonly ConcurrentQueue<object> _eventQueue = new();

    public IDisposable Subscribe<TEvent>(Action<TEvent> handler)
    {
        var type = typeof(TEvent);

        if (!_handlers.TryGetValue(type, out var handlers))
        {
            handlers = [];
            _handlers[type] = handlers;
        }

        handlers.Add(handler);

        return new Subscription(() =>
        {
            handlers.Remove(handler);

            if (handlers.Count == 0)
            {
                _handlers.Remove(type);
            }
        });
    }

    public void Publish<TEvent>(TEvent evt)
    {
        Dispatch(evt);
    }

    public void Enqueue<TEvent>(TEvent evt)
    {
        _eventQueue.Enqueue(evt!);
    }

    public void Flush()
    {
        while (_eventQueue.TryDequeue(out var evt))
        {
            DispatchDynamic(evt);
        }
    }

    private void Dispatch<TEvent>(TEvent evt)
    {
        var type = typeof(TEvent);

        if (!_handlers.TryGetValue(type, out var handlers))
        {
            return;
        }

        var snapshot = handlers.ToArray();
        foreach (var handler in snapshot)
        {
            ((Action<TEvent>)handler)(evt);
        }
    }

    private void DispatchDynamic(object evt)
    {
        var type = evt.GetType();

        if (!_handlers.TryGetValue(type, out var handlers))
        {
            return;
        }

        var snapshot = handlers.ToArray();
        foreach (var handler in snapshot)
        {
            try
            {
                handler.DynamicInvoke(evt);
            }
            catch (TargetInvocationException e)
            {
                _logger.Error(e.InnerException, "{Handler} failed to handle {Event}", handler.Method.Name, type.Name);
            }
        }
    }

    private sealed class Subscription : IDisposable
    {
        private readonly Action _unsubscribe;
        private bool _disposed;

        public Subscription(Action unsubscribe)
        {
            _unsubscribe = unsubscribe;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            _unsubscribe();
        }
    }
}