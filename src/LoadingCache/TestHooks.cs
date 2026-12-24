namespace LoadingCache;

internal sealed class LoadingCacheTestHooks
{
    // Per-engine frozen clock for deterministic coarse-TTL tests. It does not
    // replace the precise provider or mutate the process-wide production ticker.
    internal Expiration.CoarseExpirationClock? CoarseExpirationClock { get; init; }

    // Opt a manual scheduler and fake clock into the default read-only pacing path.
    internal TimeProvider? ReadPacingClock { get; init; }
    internal TimeProvider? WritePacingClock { get; init; }

    // Exercise the system-clock count path with a monotonic fake clock.
    internal bool MonotonicCountClock { get; init; }

    // Observe pressure after releasing the key lock, before waiting.
    internal Action? OnWriteStripeFull { get; init; }
    internal Action? BetweenPolicyStateReads { get; init; }

    // The key owner is about to commit a policy change, or has queued it.
    internal Action? BeforePolicyChange { get; init; }
    internal Action? AfterPolicyChangeRecorded { get; init; }
    internal Action? BeforeWriteDeadlineDrain { get; init; }
    internal Action<object>? BeforeVictimRetirement { get; init; }
    internal int InitialWriteCursor { get; init; }

    // Exercise the Workstation GC lifetime protocol under either collector.
    internal int? SpareCapacity { get; init; }

    internal Action? AfterFlightInstalled { get; init; }

    internal Action? BeforePublish { get; init; }

    // Internal race-test seam. The entry snapshot is complete at this point,
    // but IsReady has not yet been release-published.
    internal Action? BeforeReadyPublish { get; init; }

    // A bulk fill has released its value and still holds the group flight.
    internal Action? AfterBulkReady { get; init; }

    // All chains have moved. Readers still start from the old directory.
    internal Action? BeforeDirectorySwap { get; init; }

    // Internal race-test seam. The entry monitor is held immediately
    // before an in-place resident replacement publishes its new value.
    internal Action? BeforeResidentValuePublished { get; init; }

    // Final entry validation or value capture has completed, immediately before commit or
    // retirement. The argument is the exact entry monitor; no entry identity is exposed.
    internal Action<object>? BeforeEntryMutationCommit { get; init; }

    // Publication/rollback has reached its final entry-owned boundary, before policy
    // finalization, refresh reservation, or exact failed-publication retirement.
    internal Action<object>? BeforeEntryPublicationCommit { get; init; }

    // A read observed expiry and released entry.Sync, before physical cleanup
    // acquires key ownership. No hook is invoked on a resident hit.
    internal Action? BeforeExpiredReadCleanup { get; init; }

    // Refresh holds entry.Sync with mutable fields prepared, before releasing
    // a complete fixed-write publication to unlocked value readers.
    internal Action? BeforeRefreshSnapshotPublished { get; init; }

    // Rollback holds entry.Sync after restoring the value but before restoring
    // its timestamps and releasing a complete fixed-write publication.
    internal Action? BeforeRefreshSnapshotRestored { get; init; }

    // Internal race-test seam. The variable read-expiry revision has been
    // committed before this callback is invoked.
    internal Action? AfterReadExpiryUpdate { get; init; }

    // Internal race-test seam. The timer gate is held and the current arm
    // revision has been captured, immediately before ITimer.Change.
    internal Action? BeforeExpirationTimerArm { get; init; }

    // Internal race-test seam. The engine gate and policy gate are held while
    // policy maintenance is paused, so a ready hit can be checked independently.
    internal Action? BeforePolicyMaintenance { get; init; }

    // Internal race-test seam. The first maintenance pass found no queued read
    // event and is paused immediately before the signal handoff re-check.
    internal Action? BeforeMaintenanceSignalClear { get; init; }

    // The pass has released all cache locks but the coordinator still owns
    // the worker, allowing an exact final-write/re-arm interleaving.
    internal Action? AfterPolicyMaintenance { get; init; }

    internal Action? BeforeCompletion { get; init; }

    // Refresh-only seam after value publication and lock release, before timer
    // arming and promise completion. Tests can exercise claimed-failure rollback.
    internal Action? AfterRefreshPublished { get; init; }
}
