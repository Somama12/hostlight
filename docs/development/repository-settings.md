# Repository settings

GitHub settings for `Somama12/hostlight`. Everything below was applied on
2026-12-05 unless marked otherwise.

## Branch protection for `main`

Applied as a classic branch protection rule. Moving it to a repository ruleset is optional.


* Require a pull request before merging, with 1 approving review once there is
  more than one maintainer (a solo maintainer cannot approve their own PR; until
  then require the PR but 0 approvals).
* Dismiss stale approvals when new commits are pushed (turn on together with required approvals).
* Require status checks to pass: `Markdown lint`, `EditorConfig`, `Secret scan`,
  plus each component's build and test job as it is added.
* Require branches to be up to date before merging.
* Require linear history (squash merge only).
* Block force pushes and branch deletion.
* Require conversation resolution before merging.

## General

* Merge button: allow squash merging only; default commit message = PR title.
* Automatically delete head branches.
* Enable private vulnerability reporting, Dependabot alerts and security
  updates, secret scanning and push protection.
* Issues on, Wiki off (docs live in the repo). Discussions: not enabled yet.

## Labels

`type: bug`, `type: feature`, `type: docs`, `status: triage`,
`good first issue`, `help wanted`, and one label per component: `area: server`,
`area: agent`, `area: web`, `area: ingestion`, `area: alerting`, `area: deploy`.
The issue templates reference the `type:` and `status:` labels; create them before
the templates are used.

## Topics

`observability`, `monitoring`, `opentelemetry`, `metrics`, `logs`, `tracing`,
`apm`, `self-hosted`, `clickhouse`, `dotnet`, `datadog-alternative`.

## Hardening follow-ups

* Pin third-party GitHub Actions to full commit SHAs (Dependabot keeps them
  updated). Tags are used in the first commit because the SHAs could not be
  verified from the environment the files were written in.
