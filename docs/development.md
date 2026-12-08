# Build, test, and package Briosa Installer

The WPF app, CLI, and bootstrap launcher share a .NET 10 engine. They manage source
settings, authentication, signed catalogs, side-by-side packages, verification,
repair, removal, recovery, installer updates, read-only SDK diagnostics, reviewed
vendor SDK registration changes, and activity.
See the [review guide](review-guide.md) and [administration guide](administration.md).

## Build and validate

Use Windows x64 and the .NET SDK pinned in `global.json`. Ordinary builds and tests
require no SpatialAnalyzer installation, license, or proprietary SDK binaries.
From this repository:

```powershell
dotnet restore Briosa.Installer.slnx --locked-mode
dotnet build Briosa.Installer.slnx -c Release --no-restore
dotnet test tests/Briosa.Installer.Tests -c Release --no-build --no-restore
dotnet run --project tests/Briosa.Installer.App.Smoke -c Release --no-build --no-restore
dotnet run --project src/Briosa.Installer.App -c Release --no-build --no-restore
```

Tests cover configuration conflicts, independent updater routing, credential
isolation, signatures/expiry, malformed inputs, archive containment, integrity
failures, side-by-side installation, repair, recovery, installer selection,
bootstrap refresh, and in-use removal. The process test starts and stops only its
own small fixture. A Credential Manager test round-trips one unique inert credential
and deletes it. Machine ACL tests use in-memory security objects.

The WPF harness loads the real resources/control tree and exercises the full workflow
with signed inert fixtures, temporary directories, and fake SDK observations.
It does not display a native window or control another application. Pass up to three
PNG paths to render the server inventory, source settings, and compact inventory;
light/dark and simulated high-contrast variants are also saved beside the first output. The harness exercises
automatic source persistence, stale requests, filtered recovery, semantic update/rollback
states, safe Activity metadata, automatic credential saves, rapid edits, close
flushing, concurrent-writer protection, write-failure recovery, and compact layout.
It also checks that the applied background, ink, and accent match the vendored brand
`colors.json`, resolved selection/text colors after live theme changes, primary,
secondary, accent, and warning text contrast, and navigation, focus, and control
boundaries in both themes. Additional renders show primary actions, source settings,
installer updates, SDK Setup, and Activity in each palette.
This is not interactive accessibility,
clean-Windows, real Artifactory/proxy, or licensed-SA validation.

## Produce a self-contained distribution

To validate real server packages from a companion Briosa checkout without starting
the server or SDK, supply a directory containing their ZIPs, checksums, and adjacent
provenance files, plus the compatibility major approved for that set. A set
that mixes majors names the approved major of each package by artifact name instead:

```powershell
./eng/Test-ServerPackages.ps1 -ArtifactDirectory ../briosa/artifacts/packages -BriosaRepository ../briosa -ExpectedCompatibilityMajor 2
./eng/Test-ServerPackages.ps1 -ArtifactDirectory ./artifacts/server-candidates -BriosaRepository ../briosa -ExpectedCompatibilityMajors @{ 'briosa-0.8.0-sa-2024.1.0508.5-win-x64' = 1; 'briosa-0.9.2-sa-2024.1.0508.5-win-x64' = 2 }
```

The harness creates a disposable publisher key, signed local catalog, settings, and
private store. It installs every supplied product into that one store and checks
schema-3 admission, receipts, the installed manifest's major, coexistence,
verification of every product, exact-package repair of one product per approved
major, and removal, for at least two server products. Pass `-CliPath`
to exercise the CLI from an extracted self-contained installer distribution. This
also covers protocol-only server updates such as the MP argument naming migration.
The installer needs no application upgrade for this migration and does not alter
consuming applications' client dependencies.

The two major parameters are mutually exclusive and have no default; a map must
name every supplied package and nothing else. They check the supplied package set;
the installer does not negotiate the server's gRPC contract. The package engine
accepts any positive uint32 compatibility major with a uint32 revision and preserves
the manifest unchanged, so a later major installs side by side without an installer
change. It rejects zero, negative, fractional, and overflowing coordinates, unknown
server manifest schemas, another SA target, and provenance that differs from the
embedded manifest; a rejected package leaves earlier products and registrations intact.
Language clients select a compatible runtime through Briosa's
[shared client library behavior](https://github.com/spatialanalyzer/briosa/blob/main/docs/architecture/client-library-behavioral-contract.md).
Inert installation does not establish SDK readiness or compatibility with an
application's existing client dependency.

Installer 0.3.0 (`1d6fd37`, spatialanalyzer/briosa-installer#19) is the minimum
for compatibility-aware servers: it is the first release that reads schema-3 server
manifests, which Server 0.7.0 and later publish. Installer 0.2.2 and earlier accept
only schema 2 and reject these packages. The package engine and CLI are unchanged
since 0.3.0 apart from comments. Because 0.3.0 accepts any positive major, a later
major published with schema-3 manifests needs no newer installer; a new manifest
schema would.

CI and release packaging run the harness against the reviewed real packages in
[`eng/server-package-candidates.json`](../eng/server-package-candidates.json). Each
entry names its public Briosa release, approved compatibility major, exact SA target,
and ZIP and provenance digests. The 0.11.0, 0.12.0, and 0.13.0 entries also record
both file sizes in bytes. The harness installs Server 0.8.0, 0.9.2, 0.10.0, 0.10.1,
0.10.2, 0.11.0, 0.12.0, and 0.13.0 for SA `2024.1.0508.5` and `2026.1.0529.7` side
by side in one store. Server 0.8.0 works with clients 0.2.0 and 0.3.0, and client
0.4.0 works with Server 0.9.x. Server 0.10.0, 0.10.1, 0.10.2, 0.11.0, 0.12.0, and
0.13.0 work with the published 0.5.0 and 0.5.1 clients and JavaScript/TypeScript
client 0.5.2.
`eng/Test-ServerPackageCandidates.ps1` downloads absent files from each package's
GitHub release (about 130 MB per package) and verifies the digests. The newest
release's provenance `sourceRevision` must equal the supplied Briosa checkout, which
supplies the catalog tools. Each older release's revision must be reachable from
Briosa `main`, checked through the GitHub compare API like the workflow pins. Each
package must then fail when a different major is approved for it alone, before the
harness installs the whole set with each package's approved major. The workflows
check out the newest source revision for the catalog tools and read no private
repository. This is package validation only: it launches no server, worker, or SA
SDK, needs no license, and does not establish licensed SA execution.

When Briosa publishes a newer server release, including a patch release for an
existing compatibility major, append its packages the same way, with their
release, major, and digests, and move the candidate catalog-tool pin to its
source revision in the same reviewed change. Earlier entries stay, so CI keeps
installing every listed release side by side; remove one only when its major is
retired.

```powershell
./eng/Test-ServerPackageCandidates.ps1 -BriosaRepository ../briosa -ArtifactDirectory ./artifacts/server-candidates
```

Workflows check out Briosa tools only at full commit SHAs reachable from Briosa
`main`; `eng/Test-BriosaSupportPins.ps1` enforces this in CI and before release
packaging. Workflows must stay within a YAML subset whose written text equals its
decoded value: plain keys; plain, single-quoted, or escape-free double-quoted
scalars; simple flow sequences; and block scalars. Escapes, tags, anchors, aliases,
flow mappings, quoted keys, tabs, and multi-line repository or ref values fail
closed. The check then accepts a literal `repository:` with exactly one sibling
`ref:` and `uses: spatialanalyzer/briosa/<path>@<sha>`; expression-valued
repositories and any other reference to the repository, such as a clone URL, also
fail. CI runs `eng/Test-BriosaSupportPinChecks.ps1` to keep those rejections
covered. Script contents are not interpreted, so workflow review still guards
against deliberately obfuscated fetches. The server-candidate catalog tools use
`68c9896` (Briosa `v0.13.0`), while the release signing tools remain pinned to
`c72e027` (Briosa `v0.9.2`). Since the previous signing pin `c19f64d`
(spatialanalyzer/briosa#174), the signing paths only SHA-pin
`actions/setup-dotnet` v6.0.0, require SDK 10.0.401, and accept schema 3 server
manifests; installer manifest handling is unchanged. Never float these pins;
move one only after reviewing the Briosa scripts it executes.

Local validation on 2026-09-25 passed against unpublished `0.9.0-dev.2` server
packages from Briosa commit `82b6ce51cb199a4e04ef3c142af4b27a8c34d1e4`
(compatibility major 2, revision 0), for both SA `2024.1.0508.5` and
`2026.1.0529.7`. A disposable signed catalog and private store exercised receipts,
coexistence, verification, and exact-package repair. Test installation records
were removed during cleanup; no server or SDK was launched and SDK registration
was unchanged. The locked Release build, all 178 core/CLI tests, and the hidden
WPF smoke harness also passed. These results validate installer handling of the
candidate manifests, not a published release or licensed SA compatibility.

```powershell
./eng/Publish-Installer.ps1 -Version 0.1.0-review.7 -OutputDirectory ./artifacts/review
```

Use a new output directory/version; existing packages are immutable. The ZIP has
one product directory containing the WPF app, CLI, launcher, bundled runtime,
licenses, documentation, checksums, and manifest. It requires no network bootstrap
or separately installed .NET. Adjacent provenance matches the embedded manifest.
Package assembly does not contact SA or publish a release.

Supply `-PublicSettingsFile`
with a valid settings document containing the actual HTTPS public catalog and
publisher public key. These values back the explicit first-use public-source choice. Engineers can
reconfigure the normal installer without an enterprise-customized build.
Production release workflows now use the reviewed public defaults and timestamp
first-party code with Azure Artifact Signing before rebuilding package hashes.
See the [release-signing runbook](https://github.com/spatialanalyzer/briosa/blob/main/docs/maintainers/release-signing.md)
for identity configuration, manual validation, pinned tooling, and key maintenance.
Ordinary CI and the local command above remain unsigned and need no Azure access.

## Release a signed installer

Releases sign only reviewed `main` code. No workflow runs on tag pushes; the
`v<version>` tag is created when the maintainer publishes the draft release.

1. Merge the release changes to `main` through a reviewed pull request.
2. Dispatch **Release signed installer** (`release.yml`) on `main` with the
   installer version, without `v`, and `publish` set to true:

   ```powershell
   gh workflow run release.yml --repo spatialanalyzer/briosa-installer --ref main -f version=<version> -f publish=true
   ```

3. Approve the `release-signing` deployment for that run. The environment accepts
   only branch `main` and requires a reviewer.
4. The workflow signs and verifies the ZIP and setup, then creates a draft GitHub
   Release `v<version>` targeting the run's commit, with the signed setup, ZIP,
   checksums, and provenance. Review the draft's target commit, assets, and notes,
   then publish it. Publishing creates the `v<version>` tag.

`eng/Resolve-InstallerRelease.ps1` accepts only branch refs: a dispatch on a tag
fails, and any branch other than `main` is an unsigned dry run that builds and
tests without signing or drafting. With `publish` false, a `main` run signs and
uploads workflow artifacts only. An existing `v<version>` tag must already point at
the run's commit, and the publish job fails if any release, including a draft,
already uses the tag. Agents may prepare release changes, but they never approve
the `release-signing` deployment or publish a draft release; those are maintainer
actions. CI runs `eng/Test-ReleaseWorkflowPolicy.ps1`, which checks these workflow
rules, and `eng/Test-ResolveInstallerReleasePolicy.ps1`, which exercises the
resolver against a disposable repository.

Every remote action is pinned to a full commit SHA with a version comment.
GitHub's Actions setting "Require actions to be pinned to a full-length commit
SHA" is on, so a workflow that references a tag or branch fails to start.
Dependabot proposes grouped pin updates weekly, once a release is a week old.
Before merging one, check that each new SHA is the upstream tag's commit. Don't merge one while a release run is in progress:
it changes workflow files on `main`, which can make GitHub refuse the draft release
(see below).

### If the draft release is refused

GitHub does not let the workflow token create a release whose commit has workflow
files that differ from `main`, for example when a workflow change merges while the
signing approval is pending. The publish job then fails after signing; nothing is
released, and its job summary repeats these steps. To release the approved commit
with the same signed files:

1. Push the tag at the run's commit with your own credentials over SSH:

   ```powershell
   git push git@github.com:spatialanalyzer/briosa-installer.git <commit>:refs/tags/v<version>
   ```

   The release tag ruleset lets organization owners create it.
2. Use **Re-run failed jobs** on the same run. With the tag in place GitHub creates
   no tag, so the publish job creates the draft with the same signed files.
3. If the draft is still refused, download the run's signed files and create the
   draft on the Releases page from the existing tag, attaching all five files:

   ```powershell
   gh run download <run-id> --repo spatialanalyzer/briosa-installer --name signed-installer --dir artifacts/release
   ```

## Build conventional Windows setup

The setup wraps the complete distribution above. It installs per-user and adds
the launcher shortcut and Windows Installed apps uninstaller:

```powershell
./eng/Install-SetupCompiler.ps1
./eng/Build-Setup.ps1 -PackageDirectory ./artifacts/review/briosa-installer-0.1.0-review.7-win-x64 -OutputDirectory ./artifacts/setup -TestIdentity
./eng/Test-Setup.ps1 -SetupPath ./artifacts/setup/briosa-installer-0.1.0-review.7-win-x64-setup.exe -PackageDirectory ./artifacts/review/briosa-installer-0.1.0-review.7-win-x64 -TestIdentity
```

Local tests use a separate product/shortcut identity and temporary store. Production
identity installation tests run only on disposable CI accounts. Release workflows
sign the uninstaller, embed it in setup, sign setup, and run the same lifecycle test
with signature verification. They also exercise the complete final signed ZIP.
CI additionally installs an older setup-version fixture containing the same app
payload, upgrades it, verifies replacement of a damaged app file, and rejects a
subsequent setup downgrade. The fixture version override is restricted to unsigned
test identities; it cannot label a production setup with a different package version.
See [setup design](architecture/0005-windows-setup.md) for ownership and update rules.

## Offline review demo

The companion `briosa` checkout supplies the shared catalog producer and signer:

```powershell
./eng/New-ReviewDemo.ps1 -OutputDirectory ./artifacts/demo -BriosaRepository ../briosa -InstallerPackage ./artifacts/review/briosa-installer-0.1.0-review.7-win-x64.zip
./artifacts/review/briosa-installer-0.1.0-review.7-win-x64/Briosa.Launcher.exe --config "$PWD/artifacts/demo/settings.json" --store "$PWD/artifacts/demo/store"
```

This creates three inert server packages across two invented SA targets plus the
real locally built installer. A temporary RSA key signs the local catalog; its
private key is deleted. The demo expires after seven days: generate a new directory
after expiry. Never launch the inert server files or treat demo versions as supported
SA releases. The older files in `examples/` demonstrate unsigned metadata only.

Validate the packaged CLI, signed catalog interoperability, install/verify/repair/
remove, installer activation, bootstrap refresh, preserved settings, and launcher
resolution without opening a window:

```powershell
./eng/Test-InstallerPackage.ps1 -PackageDirectory ./artifacts/review/briosa-installer-0.1.0-review.7-win-x64 -BriosaRepository ../briosa
```

## Configuration and operational behavior

The app opens on Installations. Navigation continues with SDK Setup, Activity,
and Settings. Settings owns every user-configurable value accepted by
`settings.json`: server and optional updater catalogs, source sharing,
authentication modes, publisher keys, and the appearance theme. Authentication/publisher dialogs are
part of that page. The application maintains schema-version metadata.
Future settings must include GUI controls using the same validation and persistence.

SDK Setup loads local installation and registry evidence on every page visit,
independently of package sources. Refresh repeats the scan on demand. A scan does
not block navigation or unrelated settings; repeated visits share an in-progress
read. Results arriving after the window closes are ignored. Change SDK opens a
separate selection and review flow before requesting Windows elevation for the
installed vendor's registration command. See [SDK registration](sdk-registration.md)
for prerequisites, CLI review commands, verification, and recovery. Ordinary tests
use a fake registration environment and never change machine registration.

Installations contains only gRPC server downloads and installed servers, even when
the source catalog also contains installers. Settings owns installer update checks,
version comparison, reviewed acquisition/selection/restart, and downloaded-installer
maintenance. Each catalog view has independent results and cancellation; source
edits invalidate both. Update labels use semantic version precedence (including
prereleases, ignoring build metadata); older releases remain explicit rollback choices.
One package-scope control in Settings → Advanced governs both inventories. Links
from server installations and installer updates open that same control. Local
inventory and the saved server catalog load automatically when Installations opens.
Returning to the page retains completed results; Refresh reloads both inventories.
Saved source changes are loaded when the page is next shown, and a tested unchanged
catalog can be reused immediately. Failed reads wait for an explicit retry.

The UI uses the built-in WPF Fluent resources with a saved System/Light/Dark theme, named Fluent
base styles, and the [approved Briosa brand palette](branding.md). The inventory
groups installed and
available servers by exact SA target; details and maintenance controls appear in
context. Settings separates Package sources, Installer updates, Appearance, and Advanced.
Settings persist automatically. Text fields debounce for 450 ms and flush on
focus loss, navigation, and close. Invalid input preserves the last valid source;
appearance can persist before setup and while source text is incomplete. Access
and publisher fields also apply automatically. Failed writes expose recovery actions
without overwriting external edits. Clean windows reload external changes on activation.
See the [redesign decision](architecture/0004-installer-ux.md) for interaction and
accessibility requirements, evidence, and remaining manual validation.

Settings use a shared GUI/CLI lock, content revision, flushed temporary file, and
replacement. Coordinate external writers: this is not an OS-wide compare-and-swap
primitive against arbitrary programs. An explicit missing/invalid configuration
fails closed. The [administration guide](administration.md) describes precedence.

Initial loading and Refresh read the saved server source. Install/repair read it again and
require the reviewed digest. Catalog reads are bounded to 30 seconds including
response bodies; acquisition has a 30-minute deadline and size limits. Cancel
stops before commit where possible. A blocked OS file/share open can outlive
cooperative cancellation; no alternate source is contacted and the transaction
must finish or release its store lock before another mutation. Directory commit
itself completes or is recovered.

The CLI's `--help` lists all commands. JSON commands emit one JSON document.
Exit codes: 0 success; 2 invalid settings/catalog arguments or file error;
3 setup required; 4 settings save conflict; 5 catalog failure; 6 management failure;
130 cancellation. Package changes require `--yes`; acquisition also requires
`--catalog-sha256` from the reviewed catalog. Secrets use standard input or a hidden
prompt, never command-line arguments.

See [the package-management decision](architecture/0003-package-management.md)
for security boundaries, transaction semantics, and remaining release validation.
