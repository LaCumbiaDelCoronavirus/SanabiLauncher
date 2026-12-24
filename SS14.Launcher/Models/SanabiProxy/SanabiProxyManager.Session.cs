using System;
using System.Threading;
using System.Threading.Tasks;
using Sanabi.Framework.Proxy;

namespace SS14.Launcher.Models.SanabiProxy;

public sealed partial class SanabiProxyManager
{
    /// <summary>
    ///     Monitoring state for one in-use profile. A new one is made whenever the in-use profile changes, so a
    ///         stale check can never mark a different profile as working.
    /// </summary>
    private sealed class Session(SanabiProxyProfile profile)
    {
        public SanabiProxyProfile Profile { get; } = profile;
        public CancellationTokenSource Cancel { get; } = new();
        public TaskCompletionSource FirstVerdict { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SemaphoreSlim Wake { get; } = new(0, 1);

        public volatile SanabiProxyState State = SanabiProxyState.Checking;
        public volatile string? Error;
        public volatile bool IsChecking;
        public DateTime? LastChecked;

        // Guards the verdict, so that a check running while a login is rejected can't end as working.
        private readonly object _verdictLock = new();
        private string? _rejectedLogin;

        /// <returns>Why the profile doesn't work, going by the check and any rejected login; null if it does.</returns>
        public string? SetVerdict(string? checkError)
        {
            lock (_verdictLock)
            {
                Error = checkError ?? _rejectedLogin;
                State = Error == null ? SanabiProxyState.Working : SanabiProxyState.Failed;
                return Error;
            }
        }

        /// <returns>False if a rejected login was already known.</returns>
        public bool RejectLogin(string error)
        {
            lock (_verdictLock)
            {
                if (_rejectedLogin != null)
                    return false;

                _rejectedLogin = error;
                Error = error;
                State = SanabiProxyState.Failed;
            }

            FirstVerdict.TrySetResult();
            return true;
        }

        public void ForgetRejectedLogin()
        {
            lock (_verdictLock)
                _rejectedLogin = null;
        }

        public void ThrowIfNotWorking()
        {
            if (State != SanabiProxyState.Working)
                throw new SanabiProxyBlockedException(Profile.Name, Error);
        }

        public void WakeUp()
        {
            // Coalesce: one pending wake-up is as good as many.
            if (Wake.CurrentCount == 0)
            {
                try
                {
                    Wake.Release();
                }
                catch (SemaphoreFullException)
                {
                }
            }
        }

        public void Stop()
        {
            Cancel.Cancel();

            // Anyone still waiting on this session's verdict re-reads the new session instead.
            FirstVerdict.TrySetResult();
        }
    }
}
