using System;

namespace ProjectGame.HotFix.Core.Events
{
    /// <summary>
    /// 单个事件订阅句柄
    /// Dispose后会自动从事件总线中取消订阅
    /// </summary>
    public sealed class EventSubscription : IDisposable
    {
        //订阅后方法会自动封装一个取消订阅委托，保存在_disposeAction中
        private Action _disposeAction;

        public bool IsDisposed => _disposeAction == null;

        public EventSubscription(Action disposeAction)
        {
            _disposeAction = disposeAction;
        }

        public void Dispose()
        {
            if (_disposeAction == null)
            {
                return;
            }

            var action = _disposeAction;
            _disposeAction = null;
            action.Invoke();
        }
    }
}
