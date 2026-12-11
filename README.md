# RpcGuardKit (Godot C# addon)

Server-authoritative RPC guards for Godot 4 / C#: composable static
predicates for gating RPC handlers, plus a fixed-window rate limiter and a
per-peer/per-action cooldown tracker. Dependency-free — only `using Godot` /
`System` / `System.Collections.Generic` / `System.Linq`.

## Files

| File | Role |
|------|------|
| `RpcSecurity.cs` | `public static class RpcSecurity` — `RequireServer`, `RequireKnownSender`, `RequireSender`, `RequireState<TState>`, `WithinDistance`, `HasLineOfSight`, `Reject`. Plus `RpcRateLimiter` and `RpcCooldowns`, two small instantiable classes. |
| `Log.cs` | Minimal `GD.PushWarning` shim, tagged `[RpcGuardKit]`. `Reject(...)` is the only call site, but it exists, so the shim ships. |
| `KitLive.cs` | Prints the `[RpcGuardKit] live` marker once per process. |

## Install

```bash
git submodule add git@repo.billbert.co:artifactory/RpcGuardKit.git addons/RpcGuardKit
```

Submodule only: do not copy or edit the kit's files. If you already committed the
folder inline, `git rm -r --cached addons/RpcGuardKit` first; `git submodule add`
refuses a path that is already in the index.

## Wiring

No autoload and no setup step. Guard each server-side RPC handler at its top:

```csharp
using Godot;
using RpcGuardKit;

public partial class PlayerActions : Node
{
    private readonly RpcRateLimiter _limiter = new();   // prints "[RpcGuardKit] live" once
    private readonly RpcCooldowns _cooldowns = new();

    [Rpc(MultiplayerApi.RpcMode.AnyPeer)]
    private void RequestDash()
    {
        if (!RpcSecurity.RequireServer(this, nameof(RequestDash))) return;
        if (!RpcSecurity.RequireKnownSender(this, nameof(RequestDash), out var sender)) return;
        if (!_limiter.Allow(sender, nameof(RequestDash), maximum: 10, windowMs: 1000)) return;
        if (!_cooldowns.TryConsume(sender, "dash", cooldownMs: 500)) return;
        GD.Print($"peer {sender} dashes");
    }
}
```

Running the game prints `[RpcGuardKit] live` once, when the first limiter or
cooldown table is created or `RpcSecurity` is first used.

## Setup

1. Install the submodule (see Install).
2. No autoload to register — this module is static helpers plus two
   instantiable classes. Call `RpcSecurity.*` directly, and construct
   `RpcRateLimiter`/`RpcCooldowns` wherever your server-side handler code
   lives.

## API

```csharp
using RpcGuardKit;

// Inside a server-side RPC handler:
if (!RpcSecurity.RequireServer(this, nameof(RequestMove))) return;
if (!RpcSecurity.RequireKnownSender(this, nameof(RequestMove), out var sender)) return;
if (!RpcSecurity.RequireSender(sender, expectedOwnerId, nameof(RequestMove))) return;
if (!RpcSecurity.RequireState(myState, nameof(RequestMove), MyState.Playing)) return;
if (!RpcSecurity.WithinDistance(playerPos, targetPos, 5f, nameof(RequestMove), sender)) return;

// Fixed-window rate limiting, keyed per (peer, action):
var limiter = new RpcRateLimiter();
if (!limiter.Allow(sender, nameof(RequestMove), maximum: 10, windowMs: 1000)) return;

// Per-peer/per-action cooldowns:
var cooldowns = new RpcCooldowns();
if (!cooldowns.TryConsume(sender, "dash", cooldownMs: 500)) return;
```

`RpcRateLimiter` and `RpcCooldowns` both take an optional injectable clock,
`Func<long>? nowMs`. The default uses `Time.GetTicksMsec()`; passing your own
closure (as the bundled demo does) makes the time windows testable without
sleeping.

## Porting caveats

Composable static predicates — no base class is forced on the caller, which
is why this shape was chosen over the two alternatives found in the survey
(`AuthorityGate` singleton + attribute pair in one project,
`NetworkedManagerBase` inheritance in another).

**`RequireState`'s signature differs from the original.** The host project's
version was hardcoded to `SessionManager.SessionState`, the host's own nested
enum — a guard library must not know what a "session" is, so this couldn't
port 1:1:

```csharp
// Before (3DMultiplayerTemplate/Scripts/Network/RpcSecurity.cs):
public static bool RequireState(
    SessionManager.SessionState state, string action, params SessionManager.SessionState[] allowed)

// After (this module):
public static bool RequireState<TState>(
    TState state, string action, params TState[] allowed)
```

The caller's state type is now a generic parameter instead of a fixed host
enum. Callers pass whatever state type they already have; the module never
references it by name. This is the one public API in Wave 1 that does not
port 1:1 — see the task report for the full before/after discussion.

**`RequireKnownSender` also lost a coupling, without a signature change.**
The original additionally checked `SessionManager.Instance.Players.ContainsKey(sender)`
— a direct reference to the host's player registry singleton. That check is
cut; the module only verifies `sender > 0` (a remote sender id was resolved
for this call at all). A host project that wants "is this peer actually
registered" on top of that should compose it at the call site, e.g.
`RpcSecurity.RequireKnownSender(this, action, out var sender) && MyRegistry.Contains(sender)`.

**`RpcRateLimiter` and `RpcCooldowns` take an injectable `Func<long> nowMs`
clock**, which is what makes their windows testable without sleeping; the
default uses wall time. Rate-limit budgets are keyed per `(peer, action)`.

**`RequireServer` and `RequireKnownSender` need a live multiplayer peer, and
`HasLineOfSight` needs a physics space with colliders** — none is exercised
end-to-end by the bundled demo, so verify them in your own project. The demo
*does* assert one meaningful thing about `RequireServer` offline (see below).

### The `OfflineMultiplayerPeer` trap — and why `RequireServer` needed a fix

Godot 4.6 auto-attaches an `OfflineMultiplayerPeer` to every `SceneTree`, so
`Multiplayer.HasMultiplayerPeer()` and, critically, `Multiplayer.IsServer()`
both report `true` even with **no real peer connected** (confirmed by
running the demo's diagnostic build: `IsServer=True` with only the default
offline peer attached). Left unguarded, `RequireServer` — a
server-authority check — would silently pass in a single-player/no-network
run, which for a security-guard module is a genuinely bad outcome: a build
that never establishes real networking would still believe every RPC handler
is running "on the server."

`RequireServer` now also requires a genuine, non-offline peer:

```csharp
context.Multiplayer.MultiplayerPeer is not null and not OfflineMultiplayerPeer &&
context.Multiplayer.IsServer()
```

This is the same pattern NetClockKit uses for its own offline-peer trap
(Task 3). The demo's smoke harness asserts this directly: `RequireServer`
must reject when only the default offline peer is present.

`RequireKnownSender` was checked too: it calls
`Multiplayer.GetRemoteSenderId()`, not `HasMultiplayerPeer()`/`IsServer()`.
Empirically (same diagnostic build), `GetRemoteSenderId()` returns `0`
offline — it is not spoofed to a fake nonzero id by the offline peer — so
`RequireKnownSender`'s existing `sender > 0` check already rejects offline
calls correctly. No fix was needed there; the trap does not apply.
