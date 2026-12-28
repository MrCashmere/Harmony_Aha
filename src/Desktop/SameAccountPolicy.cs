namespace CommShare.Desktop;

/// <summary>
/// Deterministic guard policy for background same-account auto-connection:
/// respects explicit user Stop, suppresses loops on phone rejection/account mismatch/trust loss,
/// and applies bounded backoff between transient retries.
/// </summary>
internal sealed class SameAccountPolicy
{
    private readonly object gate = new();
    private bool autoConnectEnabled;
    private bool manualStopSuppressed;
    private bool accountMismatchSuppressed;
    private bool rejectionSuppressed;
    private int transientFailures;
    private long lastAttemptMs;
    private long nextAllowedMs;

    internal SameAccountPolicy(bool autoConnectEnabled) => this.autoConnectEnabled = autoConnectEnabled;

    internal bool AutoConnectEnabled
    {
        get { lock (gate) return autoConnectEnabled; }
    }

    internal void SetAutoConnectEnabled(bool enabled)
    {
        lock (gate)
        {
            autoConnectEnabled = enabled;
            if (enabled)
            {
                manualStopSuppressed = false;
                accountMismatchSuppressed = false;
                rejectionSuppressed = false;
                transientFailures = 0;
                nextAllowedMs = 0;
            }
        }
    }

    internal bool CanAutoConnect(bool canUseSavedPhone, bool grantReady, bool hasActiveSession,
        long nowMs, bool proximityOverride = false)
    {
        lock (gate)
        {
            if (!autoConnectEnabled || manualStopSuppressed || accountMismatchSuppressed || rejectionSuppressed)
                return false;
            if (!canUseSavedPhone || !grantReady || hasActiveSession) return false;
            if (nowMs < nextAllowedMs)
            {
                if (proximityOverride && lastAttemptMs > 0 && nowMs - lastAttemptMs >= 15000)
                    return true;
                return false;
            }
            return true;
        }
    }

    internal void RecordAttempt(long nowMs)
    {
        lock (gate)
        {
            lastAttemptMs = nowMs;
            nextAllowedMs = nowMs + 15000;
        }
    }

    internal void RecordConnected()
    {
        lock (gate)
        {
            transientFailures = 0;
            manualStopSuppressed = false;
            accountMismatchSuppressed = false;
            rejectionSuppressed = false;
            nextAllowedMs = 0;
        }
    }

    internal void RecordManualStop()
    {
        lock (gate) manualStopSuppressed = true;
    }

    internal void RecordManualStart()
    {
        lock (gate)
        {
            manualStopSuppressed = false;
            accountMismatchSuppressed = false;
            rejectionSuppressed = false;
            transientFailures = 0;
            nextAllowedMs = 0;
        }
    }

    internal void RecordPairingCompleted()
    {
        lock (gate)
        {
            manualStopSuppressed = false;
            accountMismatchSuppressed = false;
            rejectionSuppressed = false;
            transientFailures = 0;
            nextAllowedMs = 0;
        }
    }

    internal void RecordSessionEnd(string? failedAt, bool needsPairing, bool cancelled, long nowMs)
    {
        lock (gate)
        {
            if (cancelled) return;
            if (needsPairing || failedAt is "trust" or "identity-mismatch" or "local-binding" or "proof-failed" or "group-unavailable")
            {
                rejectionSuppressed = true;
                return;
            }
            if (failedAt == "account-mismatch")
            {
                accountMismatchSuppressed = true;
                return;
            }
            if (failedAt is "mobile-rejected" or "direct-rejected" or "firewall")
            {
                rejectionSuppressed = true;
                return;
            }
            transientFailures = Math.Min(transientFailures + 1, 4);
            long delayMs = transientFailures switch
            {
                1 => 20000,
                2 => 40000,
                _ => 90000
            };
            nextAllowedMs = nowMs + delayMs;
        }
    }
}
