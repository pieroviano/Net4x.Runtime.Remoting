using System.Collections.Generic;
using System.Threading;
using Net4x.Runtime.Remoting.Internal;

namespace System.Runtime.Remoting.Lifetime
{
    /// <summary>
    /// Polls leases, asks sponsors to renew the ones about to expire, and unpublishes objects whose
    /// lease runs out.
    /// </summary>
    internal static class LeaseManager
    {
        private sealed class Entry
        {
            public WeakReference Target = null!;
            public ILease Lease = null!;
        }

        private static readonly List<Entry> Entries = new();
        private static readonly object Sync = new();
        private static Timer? _timer;

        public static void Track(MarshalByRefObject obj, ILease lease)
        {
            lock (Sync)
            {
                Entries.Add(new Entry { Target = new WeakReference(obj), Lease = lease });
                EnsureTimer();
            }
        }

        public static void Reschedule()
        {
            lock (Sync)
            {
                if (_timer == null) return;
                var period = LifetimeServices.LeaseManagerPollTime;
                _timer.Change(period, period);
            }
        }

        private static void EnsureTimer()
        {
            if (_timer != null) return;
            var period = LifetimeServices.LeaseManagerPollTime;
            _timer = new Timer(static _ => Poll(), null, period, period);
        }

        /// <summary>
        /// Timer callback. Nothing may escape it: an unhandled exception on a timer thread ends the
        /// process, and a reaper that exists to keep a process healthy must not be able to kill it.
        /// </summary>
        private static void Poll()
        {
            try
            {
                PollCore();
            }
            catch (Exception)
            {
                // A lease that cannot be reaped this time round will be retried on the next tick.
            }
        }

        private static void PollCore()
        {
            List<Entry> snapshot;
            lock (Sync) snapshot = new List<Entry>(Entries);

            var dead = new List<Entry>();

            foreach (var entry in snapshot)
            {
                var target = entry.Target.Target as MarshalByRefObject;
                if (target == null) { dead.Add(entry); continue; }

                if (entry.Lease is not Lease lease || lease.IsInfinite) continue;
                if (lease.CurrentState != LeaseState.Expired) continue;

                if (TryRenewViaSponsors(lease)) continue;

                lease.MarkExpired();
                IdentityTable.RevokeInstance(target);
                dead.Add(entry);
            }

            if (dead.Count == 0) return;
            lock (Sync)
                foreach (var d in dead) Entries.Remove(d);
        }

        private static bool TryRenewViaSponsors(Lease lease)
        {
            var sponsors = lease.Sponsors;
            if (sponsors.Length == 0) return false;

            foreach (var sponsor in sponsors)
            {
                try
                {
                    // A sponsor is usually a remote object, so this is a real network call that can
                    // hang or fail; a sponsor that cannot answer must not keep the object alive.
                    var renewal = RunWithTimeout(() => sponsor.Renewal(lease), lease.SponsorshipTimeout);
                    if (renewal > TimeSpan.Zero)
                    {
                        lease.Renew(renewal);
                        return true;
                    }
                }
                catch (Exception)
                {
                    lease.Unregister(sponsor);
                }
            }
            return false;
        }

        private static TimeSpan RunWithTimeout(Func<TimeSpan> action, TimeSpan timeout)
        {
            if (timeout <= TimeSpan.Zero) return action();

            var task = System.Threading.Tasks.Task.Run(action);
            if (task.Wait(timeout)) return task.Result;

            // The sponsor is still blocked and its answer is no longer wanted, but somebody has to
            // observe the outcome or a later failure resurfaces as an unobserved task exception.
            _ = task.ContinueWith(
                static t => _ = t.Exception,
                System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
            return TimeSpan.Zero;
        }

        internal static void ResetForTests()
        {
            lock (Sync)
            {
                Entries.Clear();
                _timer?.Dispose();
                _timer = null;
            }
        }
    }
}
