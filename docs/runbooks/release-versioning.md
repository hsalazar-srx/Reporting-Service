# Release Versioning

How Reporting-Service's version is kept, and what to do before and after a deploy to UAT. These are the same rules
as SM-Portal's (`SM-Portal/docs/runbooks/RELEASE_VERSIONING.md`, decision 008), with this repo's own number.

---

## What the version is

`GET /api/v1/health` returns `"version": "1.1.0+a5416b9"`:

- **`1.1.0`, the release number:** set by you, once per release, in `Directory.Build.props` (`<Version>`). It is the
  only place it is written.
- **`a5416b9`, the commit:** stamped by the .NET SDK at build, and shortened by `BuildVersion.cs`. It tells two builds
  of one number apart.

SM-Portal shows this version beside its own (`GET /api/version` → `reporting`), and every feedback item records it.

## Which number to choose

| Change in the release | Bump |
|---|---|
| Fixes only | PATCH, 1.1.0 → 1.1.1 |
| Something new or changed: endpoints, report, Workbench slice | MINOR, 1.1.1 → 1.2.0 |
| An incompatible change to an API callers already use | MAJOR |

- **Never reuse a number** that reached UAT.
- **A Workbench schema upgrade isn't a MAJOR,** but it is one-way (runbook 7d.1, 7f.1). Write it in the changelog.
- **This service is at 1.x,** because its reports already run in production.

## Procedure

**The number is stamped at build, so it changes before the build, not after the deploy.**

**Before building:**
1. **Choose the number.** If SM-Portal is released with it, decide both numbers together.
2. **Edit `Directory.Build.props`:** `<Version>1.1.0</Version>`.
3. **`CHANGELOG.md`:**
   - rename `## Unreleased` to `## 1.1.0 - <date>`, and add a new empty `## Unreleased` above it;
   - note anything **one-way** (a schema upgrade) and any **new setting** the deploy needs (for example
     `CancelledStatuses`, runbook 7e.1).
4. **Run** `dotnet test`.
5. **Commit:** `chore(release): v1.1.0`, containing only `Directory.Build.props` and the changelog.
6. **Build from a clean tree** (`git status` shows nothing to commit), then publish as `uat-deployment.md` Section 4
   says.

   The SDK doesn't mark uncommitted changes, so building from a clean tree is the only guard.

**After deploying to UAT** (uat-deployment.md Sections 6 and 7):

7. **Check:** `Invoke-RestMethod https://srxwebapp1/reporting/api/v1/health | Select-Object version` shows
   `1.1.0+<the release commit>` (`git log -1 --format=%h`).
8. **Tag the deployed commit, once the smoke tests pass:**

   ```powershell
   git tag -a v1.1.0 -m "UAT <date>: <one line on what the release brings>"
   git push origin v1.1.0
   ```

**When UAT finds a problem:** fix it and release the next PATCH. Don't move a tag.

**Promoting to production:** deploy the same tagged commit, and it keeps its number. Anything changed in between is a
new release.

## Quick reference

| Question | Answer |
|---|---|
| Health shows `1.0.0+…` after a release | `Directory.Build.props` wasn't changed before the build, or an old publish folder was copied. |
| Health has no `version` | The build predates `a5416b9`. |
| Do I bump for a docs-only change? | No. Nothing was deployed. |
