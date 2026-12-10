#nullable enable
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Newtonsoft.Json;

using EastFive.Azure.Auth;
using EastFive.Azure.Persistence.AzureStorageTables;
using EastFive.Persistence;
using EastFive.Persistence.Azure.StorageTables;
using EastFive.Serialization;

namespace EastFive.Azure.Login
{
    /// <summary>
    /// Wrong passwords given for one username, known or not. After <see cref="FreeFailures"/> the
    /// username waits a minute, and each further wrong password doubles the wait, up to an hour.
    /// A right password, or a Super Admin setting the password, clears the row; failures a day old
    /// are forgotten. Separately, every password check spends from a per-host budget of
    /// <see cref="SessionServerConfiguration.PasswordChecksPerSecond"/>, so rotating usernames
    /// cannot buy unlimited slow hashes. While waiting, or over the budget, the password is not
    /// checked and the answer is <see cref="TooManyAttempts"/>.
    /// </summary>
    [StorageTable]
    public struct PasswordAttempts : IReferenceable
    {
        [JsonIgnore]
        public Guid id => attemptsRef.id;

        [RowKey]
        [StandardParititionKey]
        public IRef<PasswordAttempts> attemptsRef;

        [ETag]
        public string eTag;

        [Storage]
        public int failures;

        [Storage]
        public DateTime lastFailure;

        public const string TooManyAttempts = "Too many attempts. Try again in a few minutes.";

        /// <summary>Seconds of budget a quiet host saves up for a burst of sign-ins.</summary>
        public const int BurstSeconds = 10;

        private const int FreeFailures = 5;
        private static readonly TimeSpan FirstWait = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan LongestWait = TimeSpan.FromHours(1);
        private static readonly TimeSpan Forgotten = TimeSpan.FromDays(1);

        public static IRef<PasswordAttempts> GetRef(string userIdentification) =>
            userIdentification.MD5HashGuid().AsRef<PasswordAttempts>();

        private int FailuresAt(DateTime now) => now - lastFailure > Forgotten ? 0 : failures;

        private bool IsWaitingAt(DateTime now)
        {
            var count = FailuresAt(now);
            if (count < FreeFailures)
                return false;
            var doublings = count - FreeFailures;
            var wait = doublings >= 6
                ? LongestWait
                : TimeSpan.FromTicks(Math.Min(FirstWait.Ticks << doublings, LongestWait.Ticks));
            return now < lastFailure + wait;
        }

        /// <summary>
        /// Counts a check as a wrong password before it is made, unless the username must wait;
        /// false when it must. A right password then clears the row. Counting first, under the
        /// row's ETag, is what stops concurrent checks from all passing before any is recorded.
        /// </summary>
        internal static Task<bool> TryReserveAsync(IRef<PasswordAttempts> attemptsRef, DateTime now) =>
            attemptsRef.StorageCreateOrUpdateAsync<PasswordAttempts, bool>(
                async (created, attempts, saveAsync) =>
                {
                    if (!created && attempts.IsWaitingAt(now))
                        return false;
                    attempts.failures = (created ? 0 : attempts.FailuresAt(now)) + 1;
                    attempts.lastFailure = now;
                    await saveAsync(attempts);
                    return true;
                });

        internal static Task ClearAsync(IRef<PasswordAttempts> attemptsRef) =>
            attemptsRef.StorageDeleteAsync(_ => true, () => false);

        #region Clock

        private static readonly AsyncLocal<Func<DateTime>?> clock = new();

        /// <summary>The current UTC time, overridable per async flow by tests.</summary>
        internal static DateTime UtcNow => clock.Value is { } now ? now() : DateTime.UtcNow;

        /// <summary>Overrides <see cref="UtcNow"/> for the current async flow until disposed.</summary>
        internal static IDisposable UseClock(Func<DateTime> now)
        {
            var previous = clock.Value;
            clock.Value = now;
            return new Scope(() => clock.Value = previous);
        }

        #endregion

        #region Hash budget

        private static readonly HashBudget hostBudget = new();
        private static readonly AsyncLocal<(HashBudget budget, double perSecond)?> scopedBudget = new();

        /// <summary>Takes one password check from the budget; false when it is spent.</summary>
        internal static bool TryTakeHash()
        {
            if (scopedBudget.Value is { } scoped)
                return scoped.budget.TryTake(scoped.perSecond, (UtcNow - DateTime.UnixEpoch).TotalSeconds);
            var perSecond = EastFive.Configuration.Configured.Get<SessionServerConfiguration, double>(
                config => config.PasswordChecksPerSecond,
                _ => SessionServerConfiguration.DefaultPasswordChecksPerSecond);
            return hostBudget.TryTake(perSecond, Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
        }

        /// <summary>Gives back a check taken by <see cref="TryTakeHash"/> and not made.</summary>
        internal static void ReturnHash() => (scopedBudget.Value?.budget ?? hostBudget).Return();

        /// <summary>
        /// A budget of its own, full, for the current async flow until disposed, refilled by
        /// <see cref="UtcNow"/>, so that a test neither drains nor depends on the host's.
        /// </summary>
        internal static IDisposable UseHashBudget(double hashesPerSecond)
        {
            var previous = scopedBudget.Value;
            scopedBudget.Value = (new HashBudget(), hashesPerSecond);
            return new Scope(() => scopedBudget.Value = previous);
        }

        private sealed class HashBudget
        {
            private readonly object gate = new();
            private double tokens = double.NaN;
            private double capacity;
            private double lastSeconds;

            public bool TryTake(double perSecond, double nowSeconds)
            {
                if (!double.IsFinite(perSecond))
                    perSecond = SessionServerConfiguration.DefaultPasswordChecksPerSecond;
                lock (gate)
                {
                    // At least one, or a rate under one per burst could never admit a check.
                    capacity = perSecond > 0 ? Math.Max(1, perSecond * BurstSeconds) : 0;
                    tokens = double.IsNaN(tokens)
                        ? capacity
                        : Math.Min(capacity, tokens + Math.Max(0, nowSeconds - lastSeconds) * perSecond);
                    lastSeconds = nowSeconds;
                    if (tokens < 1)
                        return false;
                    tokens -= 1;
                    return true;
                }
            }

            public void Return()
            {
                lock (gate)
                    tokens = Math.Min(capacity, tokens + 1);
            }
        }

        #endregion

        private sealed class Scope : IDisposable
        {
            private readonly Action restore;

            public Scope(Action restore) => this.restore = restore;

            public void Dispose() => restore();
        }
    }
}
