using Besm6.Architecture.Numerics;
using Besm6.Runtime.Timing;
using Besm6.Runtime.Timing.Calendar;

namespace Besm6.Runtime.Modeling;

internal sealed partial class HardwareBufferedMemory
{
    private sealed class Store
    {
        internal required Pending Pending;
        internal required MappedStoreAdmission Admission;
        internal required Action Completed;
        internal bool Accepted, WaitingPublication, PanelPublished;
        internal HardwareBufferedMemoryToken PublicationToken;
    }
    private Store? _store;

    /// <summary>BRZ (БРЗ) accepts first; MRAM publication uses the common FIFO port.</summary>
    internal HardwareBufferedMemoryToken StoreOperand(uint address, Word48 word, Action completed)
    {
        ArgumentNullException.ThrowIfNull(completed);
        if (_store is not null) throw new InvalidOperationException("A buffered store is already waiting.");
        ulong id = _nextId;
        _nextId = checked(id + 1);
        var admission = _backend.AdmitHardwareStore(address, word);
        var pending = new Pending { Token = new(this, id), Store = true, ReadOwner = this };
        var store = new Store { Pending = pending, Admission = admission, Completed = completed };
        Track(pending);
        pending.LocalEvent = _timeline.Schedule(BufferHitLatency,
            static (context, _) => ((Store)context).Pending.ReadOwner.ContinueStore((Store)context), store);
        _store = store;
        return pending.Token;
    }

    private void ContinueStore(Store store)
    {
        if (!ReferenceEquals(_store, store) || store.WaitingPublication) return;
        store.Pending.LocalEvent = default;
        if (!store.Accepted)
        {
            var acceptance = _backend.AcceptHardwareStore(store.Admission, store.PanelPublished);
            store.Accepted = acceptance != BufferedStoreAcceptance.WaitingForSlot;
            if (acceptance == BufferedStoreAcceptance.Accepted) { CompleteStore(store); return; }
        }
        // An accepted value and any already-started MRAM cycle survive CPU cancellation.
        if (TryPublishOldest(_ =>
            {
                if (!ReferenceEquals(_store, store)) return;
                store.WaitingPublication = false; store.PanelPublished = true;
                if (store.Accepted) CompleteStore(store); else ContinueStore(store);
            }, out var token)) { store.WaitingPublication = true; store.PublicationToken = token; }
    }

    private void CompleteStore(Store store)
    {
        Untrack(store.Pending); _store = null;
        store.Completed();
    }

    private void ResumeWaitingStore()
    {
        if (_store is { WaitingPublication: false } store && store.Pending.LocalEvent == default)
            store.Pending.LocalEvent = _timeline.Schedule(new HardwareDuration(0),
                static (context, _) => ((Store)context).Pending.ReadOwner.ContinueStore((Store)context), store);
    }

    private void CancelWaitingStore(HardwareBufferedMemoryToken token)
    {
        if (_store is { } store && store.Pending.Token == token) _store = null;
        else if (_store is { } waiting)
        {
            if (waiting.PublicationToken == token) waiting.WaitingPublication = false;
            ResumeWaitingStore();
        }
    }
}
