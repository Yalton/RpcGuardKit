using System;
using System.Collections.Generic;
using System.Linq;
using Godot;

namespace RpcGuardKit;

/// <summary>Small, composable validation helpers for server-side RPC request handlers.</summary>
public static class RpcSecurity
{
    // The first use of any kit type prints the liveness marker.
    static RpcSecurity() => KitLive.Announce();

    // Godot 4.6 auto-attaches an OfflineMultiplayerPeer to every SceneTree, so
    // Multiplayer.IsServer() reports true (unique id defaults to 1) even with
    // no real peer connected. Left unguarded, a single-player/no-network build
    // would silently satisfy this server-authority check. Require a genuine,
    // non-offline peer as well.
    public static bool RequireServer(Node context, string action) =>
        context.Multiplayer.MultiplayerPeer is not null and not OfflineMultiplayerPeer &&
        context.Multiplayer.IsServer() ||
        Reject(action, 0, "handler is not running on the server");

    public static bool RequireKnownSender(Node context, string action, out long sender)
    {
        sender = context.Multiplayer.GetRemoteSenderId();
        return sender > 0 || Reject(action, sender, "unable to resolve a remote sender for this call");
    }

    public static bool RequireSender(long sender, long expected, string action) =>
        sender == expected || Reject(action, sender, $"sender does not own peer {expected}");

    public static bool RequireState<TState>(
        TState state, string action, params TState[] allowed) =>
        allowed.Contains(state) || Reject(action, 0, $"invalid state {state}");

    public static bool WithinDistance(Vector3 from, Vector3 to, float maximum, string action, long sender) =>
        from.DistanceSquaredTo(to) <= maximum * maximum ||
        Reject(action, sender, $"distance exceeds {maximum:0.##}m");

    public static bool HasLineOfSight(
        Node3D context, Vector3 from, Vector3 to, Godot.Collections.Array<Rid> exclude,
        GodotObject expectedCollider, string action, long sender)
    {
        var query = PhysicsRayQueryParameters3D.Create(from, to);
        query.Exclude = exclude;
        var hit = context.GetWorld3D().DirectSpaceState.IntersectRay(query);
        return hit.TryGetValue("collider", out var collider) &&
               collider.AsGodotObject() == expectedCollider ||
               Reject(action, sender, "line of sight blocked");
    }

    public static bool Reject(string action, long sender, string reason)
    {
        Log.Warn($"Rejected {action} from peer {sender}: {reason}");
        return false;
    }
}

/// <summary>Fixed-window per-peer/per-action RPC limiter.</summary>
public sealed class RpcRateLimiter
{
    private readonly Func<long> _nowMs;
    private readonly System.Collections.Generic.Dictionary<(long Peer, string Action), Window> _windows = new();
    private readonly record struct Window(long StartedMs, int Count);

#nullable enable
    public RpcRateLimiter(Func<long>? nowMs = null)
    {
        KitLive.Announce();
        _nowMs = nowMs ?? (() => (long)Time.GetTicksMsec());
    }
#nullable restore

    public bool Allow(long peerId, string action, int maximum, long windowMs)
    {
        if (maximum <= 0 || windowMs <= 0) return false;
        var now = _nowMs();
        var key = (peerId, action);
        if (!_windows.TryGetValue(key, out var window) || now - window.StartedMs >= windowMs)
        {
            _windows[key] = new Window(now, 1);
            return true;
        }
        if (window.Count >= maximum) return false;
        _windows[key] = window with { Count = window.Count + 1 };
        return true;
    }

    public void Forget(long peerId)
    {
        foreach (var key in _windows.Keys.Where(key => key.Peer == peerId).ToArray())
            _windows.Remove(key);
    }
}

/// <summary>Per-peer/per-action server cooldown enforcement.</summary>
public sealed class RpcCooldowns
{
    private readonly Func<long> _nowMs;
    private readonly System.Collections.Generic.Dictionary<(long Peer, string Action), long> _nextAllowed = new();

#nullable enable
    public RpcCooldowns(Func<long>? nowMs = null)
    {
        KitLive.Announce();
        _nowMs = nowMs ?? (() => (long)Time.GetTicksMsec());
    }
#nullable restore

    public bool TryConsume(long peerId, string action, long cooldownMs)
    {
        if (cooldownMs < 0) return false;
        var now = _nowMs();
        var key = (peerId, action);
        if (_nextAllowed.GetValueOrDefault(key) > now) return false;
        _nextAllowed[key] = now + cooldownMs;
        return true;
    }
}
