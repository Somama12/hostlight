# Release checklist

Every release follows these steps. Items marked **maintainer** need a person
with admin rights on the repository. Nothing is tagged, published or made
public without the maintainer's go-ahead.

## 1. Ready to tag

- [ ] Every pull request for the release is merged to `main`, and CI is green
      on `main`. CI covers lint, the secret scan, the agent, server unit and
      integration tests, web tests, end to end in three browsers, packages,
      the installer lifecycle, and backup and restore.
- [ ] Every ADR the release relies on is **Accepted** in
      [`docs/architecture/decisions.md`](../architecture/decisions.md).
- [ ] A security review for the release is written (`docs/security/`), and its
      open gaps are listed in the known limitations.
- [ ] Release dry run: **Actions > Release > Run workflow** on `main` with the
      version is green. It runs the CI suite, the full-history secret scan,
      the multi-platform image build, the arm64 start check under emulation,
      and install tests of the built artifacts on Ubuntu 22.04 (with the
      installer installing Docker) and 24.04. It publishes nothing.
- [ ] Upgrade from the previous release tested, from the second release on.
      Install the previous release, then run `hostlight upgrade --artifact-dir`
      with the dry-run artifacts.
- [ ] `CHANGELOG.md` has a complete `## [<version>] - <date>` section, and
      `[Unreleased]` is empty.
- [ ] `VERSION="<version>"` is set in `scripts/install-server.sh` and
      `scripts/install-agent.sh`. The workflow refuses to build otherwise.
- [ ] README and docs say what the release does and does not do. They make no
      performance claims without a benchmark report.
- [ ] Performance benchmarks, once they are part of the release: run on the
      reference VM, with a report written from the actual numbers.

## 2. Tag and build (maintainer)

- [ ] The **maintainer** approves the release.
- [ ] Tag `main`: `git tag -a v<version> -m "Hostlight <version>" && git push origin v<version>`.
  Without git access, run the Release workflow by hand on `main` with **release** ticked instead: it tags the tested commit itself after every check passes.
- [ ] The **Release** workflow:
  - runs the CI suite and the secret scan again
  - pushes `ghcr.io/somama12/hostlight-server:<version>` for amd64 and arm64
  - packs the server bundle pinned to the image digest
  - installs the real artifacts on both test VMs (pulling the pushed image)
  - creates a **draft** GitHub release with the server bundle, agent packages,
    both install scripts, `SHA256SUMS`, the image digest and the source commit

  If any step fails, no release is created. The pushed image tag stays
  private until step 4. Delete it if the release is abandoned.

## 3. Check the draft (before publishing)

- [ ] The draft lists every artifact, and `sha256sum -c SHA256SUMS` passes on
      a download.
- [ ] The release notes read well and link the known limitations. They state
      that files are not signed.
- [ ] Once the package is public (step 4): **Actions > Public install check**
      with `source: draft`. It installs on clean Ubuntu 24.04 and 22.04 (without
      Docker) VMs with the scripts at the tag and the anonymous image; the
      draft's files are downloaded beforehand, since drafts are not public.

## 4. Publish (maintainer)

The install commands in the README use `raw.githubusercontent.com/.../v<version>/`
and the release download URLs. Both need a public repository, a pushed tag and
a published release.

- [ ] For the first public release, the **maintainer** makes the repository
      public: **Settings > General > Danger Zone > Change visibility**. Then
      check branch protection, secret scanning and push protection, Dependabot
      alerts and private vulnerability reporting
      ([repository settings](../development/repository-settings.md)).
- [ ] The **maintainer** makes the GHCR package `hostlight-server` public.
      Packages start private, and installs cannot pull a private image.
- [ ] The **maintainer** publishes the draft release.
- [ ] **Actions > Public install check > Run workflow** with the version and
      `source: release`.
      It installs the release on clean Ubuntu 22.04 and 24.04 VMs with the
      README's exact commands and no credentials, and reports the time to the
      first metrics. Quote that number only from this run.

## 5. After

- [ ] Open `[Unreleased]` in `CHANGELOG.md`.
- [ ] Watch issues for install problems for a week.

## v0.1.0 gates

The order agreed for the first public release:

1. Internal notes are kept out of the repository. Done: they are untracked.
2. The git history audit finds nothing that cannot be public. A full-history
   gitleaks scan also runs in every release workflow.
3. The installer, upgrade, uninstall and release pipeline are merged, and CI
   is green.
4. The release dry run is green.
5. The name "Hostlight" is checked: a preliminary search of package registries,
   GitHub and the web, then the maintainer's own USPTO search. Done: the
   maintainer keeps the name without registering a trademark for now.
6. The maintainer approves the tag, then the visibility change, the package
   visibility and the publication (steps 2 to 4).
7. The public install check is green.

Benchmarks stay paused for v0.1.0, and no performance figures are claimed.
Signed artifacts and an SBOM are planned for a later release. v0.1.0 ships
SHA-256 checksums only.
