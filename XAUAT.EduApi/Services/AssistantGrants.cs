using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace XAUAT.EduApi.Services;

// One registry per EduApi instance. The paired Go worker calls this same instance.
public sealed class AssistantGrants
{
    public const string Academic = "academic-v1";
    public const string Rooms = "rooms:read";

    // A conversation may opt into these reads. Each request still consumes one grant.
    private static bool Allows(string granted, string requested) =>
        granted == Academic
            ? requested is UserDataScopes.Exams or UserDataScopes.Courses or UserDataScopes.Scores
                or UserDataScopes.Program or Rooms
            : granted == requested;

    public sealed class Session(string cookie, string student, string service, string scope, CancellationToken request)
    {
        public string Cookie { get; } = cookie;
        public string Student { get; } = student;
        public string Service { get; } = service;
        public string Scope { get; } = scope;
        public Extensions.EduSystemMode Mode => Extensions.EduSystemMode.Undergraduate;
        public CancellationToken Request { get; } = request;
        public DateTimeOffset Expires { get; init; } = DateTimeOffset.UtcNow.AddSeconds(30);
    }

    private readonly ConcurrentDictionary<string, Session> pending = new();
    public SemaphoreSlim Slots { get; } = new(16);
    public string Issue(Session session)
    {
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        pending[key] = session;
        return key;
    }

    public void Revoke(string key) => pending.TryRemove(key, out _);

    public Session? Consume(string key, string service, string scope) =>
        pending.TryRemove(key, out var s) && s.Expires > DateTimeOffset.UtcNow &&
        !s.Request.IsCancellationRequested && s.Service == service && Allows(s.Scope, scope)
            ? s : null;
}
