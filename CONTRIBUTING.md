# Contributing to Hostlight

Thank you for your interest. Hostlight is pre-release: the most useful
contributions right now are well-described issues from trying it (install
problems, wrong numbers, confusing screens), fixes with tests, and feedback on
the [architecture decisions](docs/architecture/decisions.md).

## Scope and non-goals

Hostlight is self-hosted observability for small teams: host metrics, logs and
alerts first, with distributed tracing and more on the
[roadmap](README.md#roadmap). It is not trying to be, for now:

* a replacement for every feature of a large commercial platform;
* Kubernetes-first, or a multi-tenant SaaS;
* continuous profiling, real-user monitoring and session replay, synthetic
  monitoring, or security analytics (SIEM);
* built around a proprietary query language;
* split into an open core and an "enterprise edition": core features stay in
  the open-source project.

## Before you start

* Read the scope above and the [roadmap](README.md#roadmap).
* For anything larger than a small fix, open an issue first so we can agree on the
  approach before you write code.
* Architectural changes need a new or updated record in
  [`docs/architecture/decisions.md`](docs/architecture/decisions.md).

## Workflow

1. Fork the repository and create a branch from `main`:
   `feat/agent-cpu-collector`, `fix/ingest-timestamp-skew`, `docs/compose-setup`.
2. Keep changes focused. One logical change per pull request.
3. Write tests. A change is not done until it has tests that exercise real
   behavior, including failure paths.
4. Run the checks locally (see [`docs/development/`](docs/development/README.md)).
5. Update the documentation in the same pull request.
6. Open a pull request using the template.

## Commit messages

We use [Conventional Commits](https://www.conventionalcommits.org/):

```text
feat(agent): add CPU utilization collector
fix(ingest): reject points with timestamps far in the future
docs: document local development setup
test(alerting): cover pending to firing transition
```

Types: `feat`, `fix`, `docs`, `test`, `refactor`, `perf`, `build`, `ci`, `chore`.

## Developer Certificate of Origin

Every commit must be signed off to certify the
[Developer Certificate of Origin](https://developercertificate.org/):

```bash
git commit -s -m "feat(agent): add CPU utilization collector"
```

This adds a `Signed-off-by:` line with your name and email. We do not require a CLA.

## Code standards

* Follow each language's conventions: .NET analyzers and `dotnet format` for C#,
  `gofmt` and `go vet` for Go, ESLint and Prettier for TypeScript.
* Handle errors explicitly; do not swallow exceptions.
* Never commit secrets, credentials or personal data.
* Frontend changes must follow the [UI design system](docs/development/ui-design.md) and use its tokens.

## Reporting bugs and requesting features

Use the issue templates. For security vulnerabilities, do **not** open a public
issue; follow [SECURITY.md](SECURITY.md).

## License

By contributing, you agree that your contributions are licensed under the
[Apache License 2.0](LICENSE).
