using System;
using System.Threading;

namespace NKitDataStore
{
    /// <summary>
    /// Injects random I/O latency to simulate HDD or network-backed storage during hang
    /// reproduction testing. Enable by setting env var NKDS_DEBUG_LATENCY=1 before launch.
    ///
    /// Delay placement:
    ///   SimulateWrite  - outside ShardFileManager._writeLock, so compression slots stay
    ///                    occupied concurrently without serialising all 8 tasks through one lock.
    ///   SimulateFlush  - before _shardFileManager.FlushWrite() in BinaryTransaction.Commit().
    ///                    Simulates a network flush round-trip (50-200 ms).
    ///   SimulateCommit - before _indexFile.AtomicCommit() in BinaryTransaction.Commit().
    ///                    AtomicCommit does multiple Flush() calls; each is a potential
    ///                    network round-trip (100-500 ms). This is the highest-value delay
    ///                    for widening the dispose/WaitAll race window.
    ///
    /// This is NOT for production use.
    /// </summary>
    internal static class DebugStorageLatency
    {
        [ThreadStatic]
        private static Random? _rng;
        private static Random Rng => _rng ?? (_rng = new Random());

        public static readonly bool Enabled = string.Equals(
            global::System.Environment.GetEnvironmentVariable("NKDS_DEBUG_LATENCY"), "1",
            StringComparison.Ordinal);

        /// <summary>
        /// When true, SimulateWriteBlock() blocks forever - simulates unresponsive network storage.
        /// Enable via env var NKDS_BLOCK_ON_WRITE=1.
        /// </summary>
        public static readonly bool BlockOnWrite = string.Equals(
            global::System.Environment.GetEnvironmentVariable("NKDS_BLOCK_ON_WRITE"), "1",
            StringComparison.Ordinal);

        /// <summary>
        /// When true, SimulateFlushBlock() blocks forever in BinaryTransaction.Commit()
        /// before FlushWrite()/AtomicCommit() - reproduces the actual user-reported 49% hang
        /// where the pipeline finishes all sections then freezes in the commit/flush path.
        /// Enable via env var NKDS_BLOCK_ON_FLUSH=1.
        /// </summary>
        public static readonly bool BlockOnFlush = string.Equals(
            global::System.Environment.GetEnvironmentVariable("NKDS_BLOCK_ON_FLUSH"), "1",
            StringComparison.Ordinal);

        private static readonly ManualResetEventSlim _blockEvent = new ManualResetEventSlim(false);

        /// <summary>
        /// Simulates per-block shard write latency (2-20 ms).
        /// Call OUTSIDE ShardFileManager._writeLock so slots stay occupied concurrently.
        /// </summary>
        public static void SimulateWrite()
        {
            if (!Enabled) return;
            Thread.Sleep(Rng.Next(2, 21));
        }

        /// <summary>
        /// Simulates a shard write that hangs indefinitely (e.g. unresponsive network share).
        /// Enabled when env var NKDS_BLOCK_ON_WRITE=1. All 8 compression slots become
        /// permanently occupied, causing _bufferSemaphore.Wait(None) to block forever on the
        /// 9th block write - reproducing the user-reported 49% hang.
        /// Call OUTSIDE _writeLock so the lock is not held while blocking.
        /// </summary>
        public static void SimulateWriteBlock()
        {
            if (!BlockOnWrite) return;
            _blockEvent.Wait(); // blocks until released - never released in test
        }

        /// <summary>Release all blocked SimulateWriteBlock() waiters (call to unfreeze during teardown).</summary>
        public static void ReleaseBlock() => _blockEvent.Set();

        /// <summary>
        /// Simulates a blocked flush/commit on the finalization path (e.g. unresponsive network share
        /// at the end of the dedupe step). Blocks until CT is cancelled or the event is set.
        /// With NKDS_BLOCK_ON_FLUSH=1 and no CT, blocks indefinitely (reproduces pre-fix hang).
        /// With NKDS_BLOCK_ON_FLUSH=1 and a watchdog CT, blocks until the watchdog fires
        /// (reproduces the post-fix behaviour: timeout converts hang to a recoverable error).
        /// </summary>
        public static void SimulateFlushBlock(CancellationToken ct = default)
        {
            if (!BlockOnFlush) return;
            _blockEvent.Wait(ct); // blocks until storage responds, event released, or CT fires
        }

        /// <summary>
        /// Simulates a shard flush (50-200 ms).
        /// Call before _shardFileManager.FlushWrite() in BinaryTransaction.Commit().
        /// </summary>
        public static void SimulateFlush()
        {
            if (!Enabled) return;
            Thread.Sleep(Rng.Next(50, 201));
        }

        /// <summary>
        /// Simulates an atomic index commit (100-500 ms per call).
        /// Call before _indexFile.AtomicCommit() in BinaryTransaction.Commit().
        /// AtomicCommit does multiple internal Flush() calls on network storage - each
        /// can be a round-trip to the server. This is the primary delay for widening
        /// the WaitAll/BeginWork race window at the dedupe-to-verify transition.
        /// </summary>
        public static void SimulateCommit()
        {
            if (!Enabled) return;
            Thread.Sleep(Rng.Next(100, 501));
        }
    }
}
