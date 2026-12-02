using System.Collections.Concurrent;
using System.Net.WebSockets;
using Aiursoft.DMS.Contracts;

namespace Aiursoft.DMS.Services.Dms;

public sealed class AgentSession(WebSocket socket, string keyHash) : IDisposable
{
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly ConcurrentDictionary<Guid, DateTime> _offerSentUtc = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _cancelSentUtc = new();
    public string KeyHash => keyHash;
    public bool Ready { get; set; }
    public Guid? InstallationId { get; set; }
    public string? AgentVersion { get; set; }
    public DateTime? LastSeenPersistedUtc { get; set; }

    internal bool ShouldSendOffer(Guid taskId, DateTime utcNow, TimeSpan cooldown) =>
        !_offerSentUtc.TryGetValue(taskId, out var sentAt) || utcNow - sentAt >= cooldown;

    internal void MarkOfferSent(Guid taskId, DateTime utcNow) => _offerSentUtc[taskId] = utcNow;

    internal bool ShouldSendCancel(Guid taskId, DateTime utcNow, TimeSpan cooldown) =>
        !_cancelSentUtc.TryGetValue(taskId, out var sentAt) || utcNow - sentAt >= cooldown;

    internal void MarkCancelSent(Guid taskId, DateTime utcNow) => _cancelSentUtc[taskId] = utcNow;

    public void Abort() => socket.Abort();
    public async Task SendAsync(AgentMessage message, CancellationToken token)
    {
        await _send.WaitAsync(token);
        try { await WebSocketJson.SendAsync(socket, message, token); }
        finally { _send.Release(); }
    }
    public void Dispose() { socket.Dispose(); _send.Dispose(); }
}

public sealed class AgentSessions
{
    private readonly ConcurrentDictionary<Guid, AgentSession> _sessions = new();
    public AgentSession Register(Guid machine, WebSocket socket, string keyHash)
    {
        var session = new AgentSession(socket, keyHash);
        if (_sessions.TryGetValue(machine, out var previous)) previous.Abort();
        _sessions[machine] = session;
        return session;
    }
    public bool Remove(Guid machine, AgentSession session) => _sessions.TryRemove(new KeyValuePair<Guid, AgentSession>(machine, session));
    public AgentSession? Get(Guid machine) => _sessions.GetValueOrDefault(machine);
}
