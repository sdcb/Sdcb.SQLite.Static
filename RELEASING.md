# Updating SQLite and publishing a release

## Upgrade

From the repository root, run `dotnet eng/Build.cs upgrade 3.55.0` with the desired upstream version. Use a .NET 10 host with SHA3-256 support, for example Ubuntu with OpenSSL 3. The example changes files locally. It does not commit or publish.

The driver reads the matching official SQLite release log, downloads the amalgamation for that year and verifies the SHA3-256 of the extracted sqlite3.c before editing files. It pins the ZIP SHA-256 and year alongside Version in Sdcb.SQLite.Static.csproj, then refreshes the README. Native builds verify the pinned ZIP. The smoke test receives its exact package reference and expected SQLite runtime version from the project through the driver. A missing release, a hash mismatch, a downgrade or a changed archive for a pinned version stops the upgrade.

Review the diff, commit to main and wait for **Build and test** to finish. Use a clean checkout or keep just one version in artifacts/package. No separate NuGet version edit is needed.

## One-time setup

* Add a NuGet.org Trusted Publishing policy for owner `sdcb`, repository `Sdcb.SQLite.Static`, workflow file `publish.yml`, environment `nuget`. Use the workflow filename only.
* The optional GitHub **repository variable** `NUGET_USER` is the policy creator's NuGet username. It defaults to `sdcb`. No persistent NuGet key is required.
* Allow tags matching `v*` on the GitHub environment `nuget`. Limit release-tag creation to trusted maintainers.

## Publish

After CI succeeds, push one tag for the tested main commit. **This publishes to NuGet.org and GitHub.**

```sh
git tag v3.54.1 <tested-commit-sha>
git push origin refs/tags/v3.54.1
```

Use the actual version from the project. Only canonical vMAJOR.MINOR.PATCH tags are accepted. A tag may point to an earlier tested main commit. A pull request run or a manually dispatched build does not qualify.

The workflow selects a successful main push of build.yml for that exact SHA and checks every native and smoke job plus matrix and pack. It checks GitHub's artifact SHA-256, the single nupkg filename, the nuspec ID, version, repository and commit, and the complete archive layout. It passes the original bytes and a sha256sum-compatible .sha256 file to the protected job. That job rechecks the tag and digest, uses NuGet OIDC, then creates a GitHub Release with both assets. No package is rebuilt. The checksum covers the original CI artifact before NuGet.org repository signing.

## Read-only checks and recovery

* `dotnet eng/Release.cs self-test <full-commit-sha>` runs offline against the package in artifacts/package. CI runs this in the pack job.
* `dotnet eng/Release.cs prepare v3.54.1 <full-commit-sha>` uses authenticated GitHub CLI read access and NuGet.org public metadata. It writes to an empty artifacts/release directory. This dry run permits a proposed tag name and checks the artifact without creating a tag. The workflow additionally requires that the actual GitHub tag resolves to that SHA.
* If the tag arrived before CI completed, wait for the green main run. To retry, select **Publish to NuGet → Run workflow** on the existing **tag**. The CLI equivalent is `gh workflow run publish.yml --ref v3.54.1`. There are no run ID or username inputs. Use a fresh dispatch after a partial publish so the preflight checks NuGet.org again.
* If the version exists, preflight compares package entries, allowing NuGet.org's added signature. A mismatch fails. A match skips NuGet and completes missing GitHub assets without replacing conflicting files. Allow time for NuGet indexing. If the CI artifact expired, rerun the full original main push while GitHub permits it. Never substitute a locally rebuilt package.
