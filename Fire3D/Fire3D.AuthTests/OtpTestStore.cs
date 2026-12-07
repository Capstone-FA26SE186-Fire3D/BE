using Fire3D.Application.Authentication;

namespace Fire3D.AuthTests;

// Fault injection wraps the real Redis in integration runs. Memory is only for existing PG-only test runs.
internal sealed class OtpTestStore(IOtpStateStore inner) : IOtpStateStore
{
    public bool FailCreate { get; set; }
    public bool FailVerify { get; set; }
    public bool FailDelete { get; set; }
    public bool FailInspect { get; set; }
    public OtpStateId LastCreated;
    public async Task CreateAsync(OtpStateId id, string hash, DateTimeOffset expiresAt, CancellationToken ct)
    {
        if (FailCreate) throw new OtpStoreUnavailableException();
        await inner.CreateAsync(id, hash, expiresAt, ct);
        LastCreated = id;
    }
    public Task<OtpCheck> InspectAsync(OtpStateId id, CancellationToken ct) => FailInspect
        ? throw new OtpStoreUnavailableException() : inner.InspectAsync(id, ct);
    public Task<OtpCheck> VerifyAsync(OtpStateId id, string hash, CancellationToken ct) => FailVerify
        ? throw new OtpStoreUnavailableException() : inner.VerifyAsync(id, hash, ct);
    public Task CopyForReplayAsync(OtpStateId id, CancellationToken ct) => inner.CopyForReplayAsync(id, ct);
    public Task DeleteAsync(OtpStateId id, CancellationToken ct) => FailDelete
        ? throw new OtpStoreUnavailableException() : inner.DeleteAsync(id, ct);
    public Task PingAsync(CancellationToken ct) => FailInspect ? throw new OtpStoreUnavailableException() : inner.PingAsync(ct);
}

internal sealed class MemoryTestOtpStore : IOtpStateStore
{
    private sealed record Entry(string Hash, DateTimeOffset Expiry, int Attempts = 0);
    private readonly Dictionary<OtpStateId, Entry> entries = [];
    public Task CreateAsync(OtpStateId id, string hash, DateTimeOffset expiresAt, CancellationToken ct)
    {
        lock (entries) entries.Add(id, new(hash, expiresAt));
        return Task.CompletedTask;
    }
    private OtpCheck Check(OtpStateId id, string? hash)
    {
        lock (entries)
        {
            if (!entries.TryGetValue(id, out var e) || e.Expiry <= DateTimeOffset.UtcNow) return new(OtpCheckStatus.Missing);
            if (e.Attempts >= 5) return new(OtpCheckStatus.Locked, 5, e.Expiry);
            if (hash is null) return new(OtpCheckStatus.Available, e.Attempts, e.Expiry);
            if (hash == e.Hash) return new(OtpCheckStatus.Matched, e.Attempts, e.Expiry);
            entries[id] = e = e with { Attempts = e.Attempts + 1 };
            return new(e.Attempts == 5 ? OtpCheckStatus.Locked : OtpCheckStatus.Invalid, e.Attempts, e.Expiry);
        }
    }
    public Task<OtpCheck> InspectAsync(OtpStateId id, CancellationToken ct) => Task.FromResult(Check(id, null));
    public Task<OtpCheck> VerifyAsync(OtpStateId id, string hash, CancellationToken ct) => Task.FromResult(Check(id, hash));
    public Task CopyForReplayAsync(OtpStateId id, CancellationToken ct)
    {
        lock (entries) entries[id.Replay()] = entries[id];
        return Task.CompletedTask;
    }
    public Task DeleteAsync(OtpStateId id, CancellationToken ct) { lock(entries) entries.Remove(id); return Task.CompletedTask; }
    public Task PingAsync(CancellationToken ct) => Task.CompletedTask;
}
