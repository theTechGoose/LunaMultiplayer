# Proposal 001 — Bubble Authority, Mod Distribution, and a Server Admin Web App

**Status:** Draft / unsubmitted
**Target:** LMP 0.29.2, KSP 1.12.x
**Scope:** three related changes, independently shippable, listed in recommended merge order.

---

## 0. Why these three together

They are separable, but they share one theme: **LMP has the data model for each of these
already, and stops one step short of using it.**

| Area | What exists today | The missing step |
|---|---|---|
| Vessel authority | `LockSystem` assigns Control / Update / UnloadedUpdate per *vessel* | No rule for when two independently-locked vessels must become one |
| Mod control | `ModControlStructure` carries a `Sha` **and** a `Link` per DLL | The server points at a hyperlink instead of serving the bytes |
| Web surface | `Server/Web/WebServer.cs` runs uhttpsharp with one read-only JSON route | No authenticated write path, so the server can't be configured from it |

Each part below is written to be reviewable on its own.

---

## Part 1 — Bubble authority

### 1.1 The model

LMP already forks **time**: a subspace is `{id, playerTime - serverTime}`
(`Server/Context/WarpContext.cs`, `Server/System/WarpSystem.cs`). Players warp into
private timelines and the server tracks the offsets.

LMP also already forks **space**, without naming it. Each client runs its own KSP with
its own `FloatingOrigin`, which is exactly a local frame with an offset from a universal
one. There is no shared physics scene and there never can be — KSP has a single active
vessel, a single origin, and Krakensbane velocity offset, all of which exist because
float precision collapses at Kerbin-scale coordinates.

So describe player state as a pair:

```
(spatial bubble, temporal subspace)
```

Two players can physically interact only when **both** coordinates coincide. Forking
either is free. **Merging either is the only hard operation.**

### 1.2 Why space is the tractable dimension

Space has a canonical shared representation that time does not: **Keplerian orbital
elements**. An unloaded vessel is not in anyone's bubble; it is on rails, in the
universal frame, as six numbers around a body.

Spatial merge therefore has a resting state. Two bubbles that drift apart need no
reconciliation — the vessels go on-rails and rejoin the shared frame automatically.

Temporal merge has no such join. Two timelines that both spent from one treasury have no
canonical collapse. That asymmetry is why this proposal formalises bubbles and
deliberately does **not** attempt general subspace merge.

### 1.3 What to build

**1.3.1 Give bubbles identity.**
A bubble is the set of vessels currently loaded in one client's physics range, keyed by
the owning player. Server-side this is derivable from existing lock state — a player's
bubble is the vessels they hold `Update`/`Control` on. Make it explicit so it can be
reasoned about and logged.

*Naming caution:* "bubble" is already taken. `SafetyBubbleDistance` in
`GeneralSettings.xml` (default 100) is launch-pad spawn-collision protection and is
unrelated. Suggest **`PhysicsDomain`** for the new concept, to avoid a collision that
would get the proposal misread on sight.

**1.3.2 Arbiter election on domain overlap.**
When two vessels under different owners come within physics range, the domains overlap
and must collapse to one authority for the duration. Election rule, in order:

1. The player holding a `Control` lock — an actively piloted vessel outranks an unmanned one.
2. If both are piloted, lowest ping to server, as a stable tiebreak both clients can compute.
3. If still tied, lowest player name ordinal — deterministic, needs no negotiation round-trip.

The loser becomes a follower for the overlap: it stops sending authoritative position for
its vessel and accepts corrections.

**1.3.3 Apply it to docking (issue #380).**
This is the payoff case, and it needs no remote simulation, because **docking craft are
co-located by definition** — they are already in one physics domain.

The hooks exist:

- `LmpClient/Harmony/ModuleDockingNode_DockToVessel.cs` already fires
  `VesselDockEvent.onDocking` (prefix) and `onDockingComplete` (postfix).
- `LmpClient/Systems/VesselCoupleSys/` already carries the couple message end to end.

Proposed flow:

1. On `onDocking`, both clients request the domain arbiter role from the server.
2. Server grants exactly one, forcing transfer of the counterpart's `Control` and
   `Update` locks for the duration. `LockSystem.AcquireLock(..., force: true)` already
   supports forced acquisition.
3. Only the arbiter runs the merge and publishes the resulting `ProtoVessel`.
4. The follower **discards its local result** and adopts the broadcast ProtoVessel wholesale.
5. On `onDockingComplete`, release the arbiter role.

Today both clients compute a merge and both publish. That is the dual-authority conflict
that destroys the docking ports and the crew.

### 1.4 Explicitly out of scope

- **Server-side physics.** The server is a headless .NET app with no Unity and no KSP
  assemblies. It cannot simulate and should not try.
- **Host-runs-KSP listen server.** This removes the "server can't simulate" objection but
  not the single-physics-domain one: a host still cannot simulate a vessel 400 km away
  that is outside its own loading range, and its frame rate would become everyone's tick
  rate.
- **General subspace merge.** See 1.2. A constrained rule — merge only when the two
  subspaces' event sets are disjoint, otherwise later-subspace-wins — is viable for small
  private servers and is left for a follow-up.

### 1.5 Related open issues

| Issue | Relationship |
|---|---|
| #380 docking destroys ports/crew | **Directly fixed** by 1.3.3 |
| #422 sync problems spawning / decoupling / docking | Same class; decouple is the inverse merge |
| #662 "Time Paradoxes Fix" (open PR) | Complementary — merge-ordering discipline. Should land first |
| #469 forced time catch-up teleports vessels | **Not fixed here.** Missing "am I alone in my subspace" check; separate, much smaller fix |
| #472 / #464 NRE after restart / NRE spam | Unrelated. Serialization and state-corruption bugs |
| #509 `BackupScenarios()` race | Unrelated. Missing lock — backup enumerates the scenario dictionary without the semaphores its mutators use |

---

## Part 2 — Mod synchronisation and distribution

### 2.1 Current behaviour

`LmpCommon/ModFile/Structure/ModControlStructure.cs` defines:

```csharp
public class DllFile
{
    public string Text { get; set; }
    public string Link { get; set; }     // <-- already a URL
    public string FilePath { get; set; }
    public string Sha { get; set; }      // <-- already content-addressed
}
```

The server loads `LMPModControl.xml` (`Server/System/ModFileSystem.cs`) and the client
validates locally (`LmpClient/Systems/Mod/ModSystem.cs`), accumulating
`MandatoryFilesNotFound`, `MandatoryFilesDifferentSha`, `MissingExpansions`,
`ForbiddenFilesFound` and `NonListedFilesFound`. On failure, `ModWindow` lists them with
a clickable **Link** and the join is refused.

So the schema already anticipates distribution. It just hands the player a hyperlink and
makes them do it by hand — and every player must land on byte-identical files or they are
bounced again.

### 2.2 Proposed

A **content-addressed mod store on the server**, keyed by the SHA already in the schema.

- `LMPServer/Mods/<sha256>/<filename>` — flat, deduplicated, immutable.
- `ModControlStructure.DllFile` gains `ServeFromServer: bool`. When true, the client may
  fetch by SHA instead of following `Link`.
- New message pair `ModFileRequestMsg` / `ModFileDataMsg`, chunked, mirroring the
  existing craft-library and screenshot transfer patterns rather than inventing a
  transport. Alternative: serve over the Part 3 HTTP endpoint — see 2.4, which is the
  recommended option.

Client flow on join, before the handshake completes:

1. Receive `ModControlStructure` as today.
2. Compute the delta against the local `DllList`.
3. If the delta is non-empty **and every missing item is `ServeFromServer`**, show a
   consent dialog listing each file, its size, its SHA and its declared origin.
4. On explicit accept, download to a staging directory — never straight into `GameData`.
5. Verify SHA per file. Any mismatch aborts the whole set.
6. Move into `GameData` and prompt for a KSP restart. **Assemblies cannot be hot-loaded**;
   there is no path where a synced mod takes effect in the running session.

### 2.3 Security — read this before implementing

**This feature is remote code execution by design.** A server operator who can push DLLs
into a client's `GameData` owns that machine, because KSP loads those assemblies with
full trust on next launch. That is not a flaw in the design; it is what the feature *is*.

Non-negotiable constraints:

- **Explicit per-session consent.** Never silent, never a remembered "always allow" for a
  server, never enabled by default.
- **SHA pinning is mandatory.** `ServeFromServer` without a `Sha` must be *rejected* by
  the client, not merely warned about. The SHA is the entire integrity story.
- **Staging directory, verify before install.** Never write into `GameData` pre-verification.
- **Path containment.** `FilePath` comes from a server-controlled XML file and is
  attacker-controlled input. Reject absolute paths, drive letters and any `..` segment;
  resolve the final path and assert it is inside `GameData` before writing. A naive
  implementation here is a trivial arbitrary-file-write.
- **Extension allowlist** — `.dll` and mod data files only.
- **Size and count caps**, so a malicious server is a nuisance rather than a disk-filler.
- The consent dialog must name the server and say plainly that the operator can run code
  on this machine. Players joining a stranger's public server must be able to decline and
  fall back to manual install via `Link`.

Recommendation: ship this **off by default**, opt-in per server, and consider restricting
it to password-protected servers on the reasoning that a shared password is a weak but
real signal of pre-existing trust.

### 2.4 Transport choice

Prefer the **HTTP endpoint from Part 3** over the Lidgren message transport:

- Lidgren is UDP and tuned for small, frequent, latency-sensitive state updates. Pushing
  multi-megabyte files through it competes directly with position sync.
- HTTP gives range requests, resume and caching for free.
- The web server already exists and already has compression middleware wired up.

Cost: mod sync then requires the website port (default 8900) to be reachable, which is not
currently required for gameplay. Make that dependency explicit in the settings comments,
and fall back to `Link` when the endpoint is unreachable.

---

## Part 3 — Server admin web app

### 3.1 Current state

`Server/Web/WebServer.cs`: uhttpsharp, an `HttpRouter` with a **single** route
(`string.Empty`) bound to `RestHandler<ServerInformation>` and `JsonResponseProvider`.
Read-only, unauthenticated, gated by `WebsiteSettings.EnableWebsite`, default port 8900,
`CompressionHandler` already in the pipeline.

Structures under `Server/Web/Structures/Settings/` already mirror most of the XML config
for read-out.

### 3.2 Proposed

Extend the same server rather than adding a second one.

**Routes**

| Route | Method | Purpose |
|---|---|---|
| `/` | GET | Unchanged. Existing JSON payload — do not break consumers |
| `/admin` | GET | Static single-page UI |
| `/api/mods` | GET | Store contents plus current `LMPModControl.xml` |
| `/api/mods` | POST | Set mandatory / optional / forbidden classification |
| `/api/mods/upload` | POST | Upload a DLL into the content-addressed store |
| `/api/mods/<sha>` | GET | **Client-facing** download endpoint for Part 2 |
| `/api/modcontrol/regenerate` | POST | Rewrite `LMPModControl.xml` from store state |

**UI**, served as static assets — no build step, no npm, vanilla JS. The project is a game
mod with a small contributor base; a front-end toolchain is a maintenance liability nobody
asked for.

Screens: list detected mods; classify each as mandatory / optional / forbidden; toggle
`ServeFromServer`; show SHA and size; and a "regenerate mod control file" action with a
diff preview before writing.

**Writing config.** `LMPModControl.xml` is read at startup into a static
(`ModFileSystem.ModControl`). Mod control changes must either force a restart or add an
explicit reload path. Do **not** mutate the static in place while clients are connected —
mid-session changes to mandatory mods would bounce players unpredictably. Recommended:
write the file, flag "restart required", surface that in the UI.

### 3.3 Security — the sharp edge

The current web server has **no authentication of any kind**. It is read-only today, so
the exposure is limited to information disclosure. **Adding a single write endpoint
changes the threat model completely**, and combined with Part 2 it becomes: anyone who can
reach port 8900 can push a DLL to every connected player.

Requirements:

- Reuse `GeneralSettings.AdminPassword`, which already exists and already gates in-game
  admin. **If it is empty, the entire `/admin` and `/api/*` surface must refuse to
  start** — do not fall back to open. Empty currently means "administration disabled", and
  that meaning must be preserved.
- Constant-time comparison for the password check.
- Separate `WebsiteSettings.EnableAdminApi` from `EnableWebsite`, defaulting **false**, so
  existing operators who expose 8900 for stats do not silently gain a write surface on
  upgrade.
- Bind the admin surface to loopback by default (`AdminListenAddress`), with remote access
  a deliberate opt-in.
- uhttpsharp is plain HTTP. The password crosses the wire in the clear. Document this, and
  keep the default loopback-only; anything else needs a reverse proxy with TLS.
- Rate-limit auth attempts.
- `ConnectionSettings.Upnp` currently opens the website port on the router automatically.
  **UPnP must not forward the admin port.** Check `Server/Upnp/` before implementing, so
  this isn't inherited by accident.

---

## 4. Sequencing

Ordered so each phase is independently reviewable, and nothing lands before its safety
prerequisites.

1. **Phase 0** — land #662 (time paradox ordering). Prerequisite for reasoning about merge
   order at all.
2. **Phase 1** — `PhysicsDomain` identity and arbiter election, with no behaviour change.
   Logging and telemetry only. Prove elections converge before acting on them.
3. **Phase 2** — apply the arbiter to docking. Fixes #380. Self-contained.
4. **Phase 3** — admin web app, **read-only plus auth first**. Establishes the auth pattern
   with nothing to lose if it is wrong.
5. **Phase 4** — mod store and write endpoints. Server-side only; no client changes.
6. **Phase 5** — client mod sync, off by default, behind the consent dialog.

Phases 1–2 and 3–5 are independent and can proceed in parallel.

## 5. Risks

- **Arbiter election adds a round-trip to docking**, an already fragile moment. Phase 1's
  logging-only stage exists to measure this before committing to it.
- **Follower-discards-local-result** may produce a visible snap for the non-arbiter player.
  Acceptable versus losing the vessel, but it needs play-testing.
- **Mod sync is the highest-risk feature in this document.** It is the one that can harm a
  user's machine rather than their save file. If review capacity is limited, ship Parts 1
  and 3 and leave Part 2.
- **Maintainer bandwidth.** Issues in this tracker have been open since 2020, and #662 is
  an unreviewed PR. A large proposal is unlikely to land — the phases are deliberately
  small so that Phase 2 can be submitted alone, as a bug fix with a test case.

## 6. Open questions

1. Should domain arbitration cover undocking/decoupling (#422) in the same change, or is
   the inverse merge different enough to separate?
2. Is `ServeFromServer` per-file the right granularity, or should it be a server-wide flag?
3. Should mod sync be refused outright on servers with no password, as a trust proxy?
4. Does the master server have any role in mod distribution, or is it strictly
   server-to-client? This document assumes strictly server-to-client.
