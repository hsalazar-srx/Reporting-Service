# Release Versioning

How Reporting-Service's version is kept, and what to do before and after a deploy to UAT. These are the same rules
as SM-Portal's (`SM-Portal/docs/runbooks/RELEASE_VERSIONING.md`, decision 008), with this repo's own number.

---

## What the version is

`GET /api/v1/health` returns `"version": "1.1.0+a5416b9"`:

- **`1.1.0`, the release number:** chosen by you, once per release. `scripts/Release.ps1 prepare` writes it in
  `Directory.Build.props` (`<Version>`), the only place it is kept.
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

## Procedure: `scripts/Release.ps1`

**The number is stamped at build, so it changes before the build, not after the deploy.** One script does the steps
and refuses the mistakes. It is the same script as SM-Portal's; `scripts/release.config.psd1` holds what differs.

**While working:** each pull request adds a line under `## Unreleased` in `CHANGELOG.md`. Note anything **one-way**
(a schema upgrade) and any **new setting** the deploy needs (for example `CancelledStatuses`, runbook 7e.1). The
**Release check** workflow fails a pull request that changes `src/` without a changelog line. If people get nothing
from a change, put `[no changelog]` in a commit message.

**To build for UAT:**

```powershell
.\scripts\Release.ps1 publish                     # default output: publish\ (git-ignored)
```

1. **It checks the tree:**
   - it refuses uncommitted changes, and untracked files under `src/`;
   - it lists other untracked files, such as the backfill scripts, as warnings.
2. **It asks for a release number when the build needs one.** That happens when Unreleased has entries, when the
   current number is spent (tagged at another commit), or when the number is lower than a released one.
   - It suggests a number from the commits since the last tag: `feat` → MINOR, otherwise PATCH, `!` or
     `BREAKING CHANGE` → MAJOR. Enter accepts the suggestion.
   - It refuses a number that isn't higher than the current one and every tag.
   - It files Unreleased under `## 1.1.0 - <date>`, runs `dotnet test`, and commits `chore(release): v1.1.0` (only
     `Directory.Build.props` and the changelog). If the tests fail, it puts the files back.
   - `.\scripts\Release.ps1 prepare` does this step on its own.
3. **It publishes,** then checks that `Reporting.Api.dll` is stamped `1.1.0+<this commit>`.
4. **It tags the commit `v1.1.0` locally.** From then on the number is spent: building other code under it is refused.

Then deploy as `uat-deployment.md` Section 4 onwards says.

**After the deploy and smoke tests** (uat-deployment.md Sections 6 and 7):

```powershell
.\scripts\Release.ps1 confirm      # asks for the version health shows
```

- Paste `version` from `GET /api/v1/health`.
- It refuses when:
  - that commit doesn't carry the number and its changelog entry;
  - the tag points elsewhere.
- Otherwise it pushes the tag (asking first). It can run on another clone than the one that built, after a `git fetch`.

**Read-only check at any time:** `.\scripts\Release.ps1 check`. Before opening a pull request:
`.\scripts\Release.ps1 check -PullRequest`.

**When UAT finds a problem:** fix it, add the changelog line, and `publish` again. It asks for the next PATCH,
because the old number is spent. Don't move a tag.

**A number tagged by publish that never reached UAT** (the deploy was abandoned) can be freed: delete the local tag
with `git tag -d v1.1.0`. Do this only if the tag was never pushed.

**Promoting to production:** deploy the same tagged commit, and it keeps its number. Anything changed in between is a
new release.

**By hand, if the script can't run:**
1. Set `<Version>`.
2. File Unreleased under the number.
3. Run `dotnet test`.
4. Commit `chore(release): v<n>`.
5. Build from a clean tree.
6. Check health after the deploy.
7. Run `git tag -a v<n>` and `git push origin v<n>`.

## Quick reference

| Question | Answer |
|---|---|
| Health shows `1.0.0+…` after a release | The build skipped `Release.ps1 publish`, or an old publish folder was copied. |
| `publish` says the number is spent | Code changed since that number was built. Add the changelog line; `publish` asks for the next number. |
| The pull request check fails on the changelog | Add a line under `## Unreleased`, or `[no changelog]` in a commit message if people get nothing. |
| Health has no `version` | The build predates `a5416b9`. |
| Do I bump for a docs-only change? | No. Nothing was deployed. |
