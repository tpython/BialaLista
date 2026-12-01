# Optional NIP-only Fallback Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Add an opt-in query parameter that checks the NIP-only flat-file hash after the supplied account and virtual-account masks miss.

**Architecture:** Keep `accountAssigned` truthful about the supplied account. With the opt-in flag and a local NIP snapshot, add `lookupMatch` with `ACCOUNT`, `NIP_ONLY`, or `NONE`; use the existing stack-based hasher with an empty account span for the NIP-only lookup. Preserve current MF fallback and default responses.

**Tech Stack:** .NET 10, C# 13, ASP.NET Core Minimal API, `ReadOnlySpan<char>`, SHA-512, memory-mapped `UInt128` hash store.

**Spec:** `docs/superpowers/specs/2026-12-01-nip-only-fallback-design.md`

## Global Constraints

- Hashing remains stack-based with `SHA512.HashData`; do not introduce heap allocations in the hashing loop.
- Keep `.bin` storage as big-endian `UInt128` values searched from the memory-mapped file; add no database.
- Keep the check API's existing behavior when `fallbackToNipOnly` is omitted or `false`.
- Keep outbound MF I/O asynchronous with `CancellationToken`; this feature must not change outbound requests.
- Preserve the existing audit channel and response fields; `accountAssigned` is `TAK` only for an account or its virtual mask.

## Review Focus

- A direct account hit must skip the NIP-only hash and report `lookupMatch: ACCOUNT` when opted in.
- A virtual-account mask hit must count as an account match and skip the NIP-only hash.
- A NIP-only hit must report `accountAssigned: NIE` and `lookupMatch: NIP_ONLY`.
- A complete local miss with the option enabled must report `accountAssigned: NIE` and `lookupMatch: NONE`.
- Missing local snapshots, fallback errors, and REGON calls must retain their current MF behavior and response shape.

---

### Task 1: Add the opt-in local lookup and document its contract

**Files:**
- Modify: `Program.cs` — bind `fallbackToNipOnly` on the keyed and unkeyed NIP check routes; leave both REGON routes unchanged.
- Modify: `Services/MultiDayWhiteListManager.cs` — accept the flag, check the NIP-only hash after account and masks miss, and add conditional `lookupMatch` values for local results. Correct the nearby comment to state that flat-file hashes may use date+NIP or date+NIP+account.
- Modify: `README.md` — document the opt-in query parameter, local-snapshot limitation, and response values.

**Interface:**
- `CheckAccountAsync(string identifier, string bankAccount, string dateIso, string idType, CancellationToken ct, bool fallbackToNipOnly = false)`.
- Default and MF-fallback results keep their current shape. Opted-in local results include `lookupMatch` with `ACCOUNT`, `NIP_ONLY`, or `NONE`.

- [x] Add an optional `[FromQuery] bool fallbackToNipOnly = false` parameter to the two NIP route handlers and pass it through the shared handler to `CheckAccountAsync`; have REGON handlers continue passing `false`.
- [x] In `CheckAccountAsync`, only when the flag is true and the direct account and virtual-mask checks miss, compute and search `ComputeTruncatedHash(rawDate, identifier, ReadOnlySpan<char>.Empty, iterations)`.
- [x] Preserve `accountAssigned` as `NIE` on an NIP-only hit; add `lookupMatch` only for opted-in local results, using `ACCOUNT` for direct/mask hits, `NIP_ONLY` for the NIP-only hit, and `NONE` for a miss.
- [x] Keep the existing fallback URL, cache key, audit record schema, and MF response unchanged when no local snapshot is available or local lookup falls back after an exception.
- [x] Update the README endpoint parameters and provide examples for enabling the option and interpreting `lookupMatch`.
- [x] Run `dotnet build WhiteListApi.slnx` and `git diff --check`; inspect the final diff for default-response compatibility and unchanged REGON/fallback behavior.

## Execution Notes

- Do not commit; leave the work local for review.
- Do not add or run tests in this task.
