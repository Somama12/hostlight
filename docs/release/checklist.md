# Release checklist

For every release. Items marked **maintainer** need a person with admin rights
on the repository; nothing is tagged or published without the maintainer's go.
Status for v0.1.0 is tracked in [`v0.1-status.md`](v0.1-status.md).

## 1. Ready to tag

- [ ] All milestone pull requests merged to `main`; CI green on `main`
      (lint, secret scan, agent, server unit + integration, web, end to end,
      packages + install + backup/restore).
- [ ] `context/progress-track.md` updated; every ADR the release relies on is
      **Accepted**.
- [ ] Security review for the release written (`docs/security/`); open gaps
      listed in the known limitations.
- [ ] Benchmarks run on the reference VM (**Actions > Benchmarks**), report
      written from the actual numbers (`docs/benchmarks/`), no regression against
      the previous baseline (or each regression explained in the report).
- [ ] New baseline stored: `bench/baselines/v<version>.json` (the run's `results.json`).
- [ ] Install guide followed on a clean VM (CI `test-install.sh`), upgrade from the
      previous release tested (from v0.2 on).
- [ ] `CHANGELOG.md`: section `## [<version>] - <date>` complete; `[Unreleased]` empty.
- [ ] `scripts/install-agent.sh`: `VERSION="<version>"`.
- [ ] README status line and docs say what the release does and does not do.

## 2. Tag and build (maintainer)

- [ ] **Maintainer** approves the release.
- [ ] Tag on `main`: `git tag -a v<version> -m "Hostlight <version>" && git push origin v<version>`.
- [ ] The **Release** workflow builds the agent packages, pushes
      `ghcr.io/somama12/hostlight-server:<version>` and creates a **draft**
      GitHub release with packages, `SHA256SUMS`, `install-agent.sh` and the
      image digest.

## 3. Check the draft (before publishing)

- [ ] Download `install-agent.sh` and a package from the draft; `sha256sum -c SHA256SUMS`.
- [ ] On a clean VM: install the server with
      `HOSTLIGHT_SERVER_IMAGE=ghcr.io/somama12/hostlight-server:<version>`, install
      an agent from the draft's files (`--package-dir`), see the host online.
- [ ] Release notes read well; known limitations linked.

## 4. Publish (maintainer)

- [ ] **Maintainer** publishes the draft release.
- [ ] **Maintainer** makes the GHCR package public if the repository is public
      (packages start private).
- [ ] Announce (optional, maintainer's call).

## 5. After

- [ ] Open `[Unreleased]` in `CHANGELOG.md`.
- [ ] Watch issues for install problems for a week.
