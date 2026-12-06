using System;

namespace Hoi4
{
    /// <summary>GAME: an event handler's removal as an IDisposable, so a synchronous engine hook (C# event) sits in
    /// a system's subscriptions list beside its EventBus subscriptions and goes with them.</summary>
    public sealed class Hoi4Unhook : IDisposable
    {
        Action undo;

        public Hoi4Unhook(Action undo) { this.undo = undo; }

        public void Dispose()
        {
            undo?.Invoke();
            undo = null;
        }
    }
}
