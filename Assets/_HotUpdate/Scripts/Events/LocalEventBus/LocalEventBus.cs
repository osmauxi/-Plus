using System;
using System.Collections.Generic;

namespace ProjectGame.HotFix.Core.Events
{
    /// <summary>
    /// 强类型本地事件总线
    /// </summary>
    public sealed class LocalEventBus : IEventBus
    {
        public static LocalEventBus Global { get; } = new LocalEventBus();

        //当前总线按 Unity 主线程模型运行，已移除旧实现中的锁对象
        private readonly Dictionary<Type, IEventStream> _streams = new();
        private readonly Action<Exception> _exceptionHandler;

        public LocalEventBus(Action<Exception> exceptionHandler = null)
        {
            _exceptionHandler = exceptionHandler ?? DefaultExceptionHandler;
        }

        //有参订阅方法
        public IDisposable Subscribe<TEvent>(Action<TEvent> handler) where TEvent : struct, ILocalEvent
        {
            return GetOrCreateStream<TEvent>().Subscribe(handler);
        }

        //无参订阅方法
        public IDisposable Subscribe<TEvent>(Action handler) where TEvent : struct, ILocalEvent
        {
            return Subscribe<TEvent>(_ => handler.Invoke());
        }

        public void Publish<TEvent>(TEvent eventData) where TEvent : struct, ILocalEvent
        {
            var stream = TryGetStream<TEvent>();
            stream?.Publish(eventData);
        }

        public void Publish<TEvent>() where TEvent : struct, ILocalEvent
        {
            //无参事件会包装一个默认的TEvent实例并发布
            Publish(default(TEvent));
        }

        public bool HasSubscribers<TEvent>() where TEvent : struct, ILocalEvent
        {
            return GetSubscriberCount<TEvent>() > 0;
        }

        public int GetSubscriberCount<TEvent>() where TEvent : struct, ILocalEvent
        {
            var stream = TryGetStream<TEvent>();
            return stream?.Count ?? 0;
        }

        public void Clear<TEvent>() where TEvent : struct, ILocalEvent
        {
            var type = typeof(TEvent);
            if (_streams.TryGetValue(type, out var stream))
            {
                _streams.Remove(type);
                stream.Clear();
            }
        }

        public void Clear()
        {
            foreach (var stream in _streams.Values)
            {
                stream.Clear();
            }

            _streams.Clear();
        }

        private EventStream<TEvent> GetOrCreateStream<TEvent>() where TEvent : struct, ILocalEvent
        {
            var type = typeof(TEvent);

            //_streams中存的是IEventStream接口类型的对象，实际存储的是EventStream<TEvent>对象，所以有一层还原
            if (_streams.TryGetValue(type, out var existingStream))
            {
                return (EventStream<TEvent>)existingStream;
            }

            var newStream = new EventStream<TEvent>(_exceptionHandler);
            _streams.Add(type, newStream);
            return newStream;
        }

        private EventStream<TEvent> TryGetStream<TEvent>() where TEvent : struct, ILocalEvent
        {
            var type = typeof(TEvent);

            return _streams.TryGetValue(type, out var stream) ? (EventStream<TEvent>)stream : null;
        }

        private static void DefaultExceptionHandler(Exception exception)
        {
            UnityEngine.Debug.LogException(exception);
        }

        private interface IEventStream
        {
            int Count { get; }

            void Clear();
        }

        //一个事件对应一个EventStream<T>，被统一存在_streams字典中
        private sealed class EventStream<TEvent> : IEventStream where TEvent : struct, ILocalEvent
        {
            private readonly List<EventSubscriber> _subscribers = new();
            private readonly Action<Exception> _exceptionHandler;

            private int _dispatchDepth;
            private int _nextSubscriberId;
            private int _subscriberCount;

            public int Count => _subscriberCount;

            public EventStream(Action<Exception> exceptionHandler)
            {
                _exceptionHandler = exceptionHandler;
            }

            public IDisposable Subscribe(Action<TEvent> handler)
            {
                var subscriberId = ++_nextSubscriberId;
                _subscribers.Add(new EventSubscriber(subscriberId, handler));
                _subscriberCount++;

                return new EventSubscription(() => RemoveSubscriber(subscriberId));
            }

            public void Publish(TEvent eventData)
            {
                if (_subscriberCount == 0)
                {
                    return;
                }

                //当前实现只记录派发开始时的数量；派发期间取消的项置空，结束后再原地压缩，因此不再分配数组快照
                var publishCount = _subscribers.Count;
                _dispatchDepth++;

                try
                {
                    for (int i = 0; i < publishCount; i++)
                    {
                        var handler = _subscribers[i].Handler;
                        if (handler == null)
                        {
                            continue;
                        }

                        try
                        {
                            handler.Invoke(eventData);
                        }
                        catch (Exception exception)
                        {
                            _exceptionHandler.Invoke(exception);
                        }
                    }
                }
                finally
                {
                    _dispatchDepth--;
                    if (_dispatchDepth == 0)
                    {
                        RemoveInactiveSubscribers();
                    }
                }
            }

            public void Clear()
            {
                if (_subscriberCount == 0)
                {
                    return;
                }

                _subscriberCount = 0;
                if (_dispatchDepth == 0)
                {
                    _subscribers.Clear();
                    return;
                }

                for (int i = 0; i < _subscribers.Count; i++)
                {
                    var subscriber = _subscribers[i];
                    subscriber.Handler = null;
                    _subscribers[i] = subscriber;
                }
            }

            private void RemoveSubscriber(int subscriberId)
            {
                for (int i = 0; i < _subscribers.Count; i++)
                {
                    if (_subscribers[i].Id != subscriberId)
                    {
                        continue;
                    }

                    _subscriberCount--;
                    if (_dispatchDepth == 0)
                    {
                        _subscribers.RemoveAt(i);
                    }
                    else
                    {
                        var subscriber = _subscribers[i];
                        subscriber.Handler = null;
                        _subscribers[i] = subscriber;
                    }

                    return;
                }
            }

            private void RemoveInactiveSubscribers()
            {
                for (int i = _subscribers.Count - 1; i >= 0; i--)
                {
                    if (_subscribers[i].Handler == null)
                    {
                        _subscribers.RemoveAt(i);
                    }
                }
            }

            private struct EventSubscriber
            {
                public readonly int Id;
                public Action<TEvent> Handler;

                public EventSubscriber(int id, Action<TEvent> handler)
                {
                    Id = id;
                    Handler = handler;
                }
            }
        }
    }
}
