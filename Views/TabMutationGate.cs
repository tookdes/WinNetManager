using System;

namespace WinNetManager.Views;

// UI dispatcher only. Each tab owns a gate: commands can't race a pending mutation,
// while tab navigation and the window dispatcher remain available.
internal sealed class TabMutationGate(Action invalidateInput)
{
    public bool IsBusy { get; private set; }

    public IDisposable? TryEnter()
    {
        if (IsBusy) return null;
        IsBusy = true;
        try { invalidateInput(); }
        catch { IsBusy = false; throw; }
        return new Lease(this);
    }

    private sealed class Lease(TabMutationGate owner) : IDisposable
    {
        private bool _released;
        public void Dispose()
        {
            if (_released) return;
            _released = true;
            owner.IsBusy = false;
            owner.NotifyInputChanged();
        }
    }

    private void NotifyInputChanged() => invalidateInput();
}
