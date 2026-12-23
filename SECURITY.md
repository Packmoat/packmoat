# Security policy

## Reporting a vulnerability

Report a vulnerability privately, through GitHub's private vulnerability reporting:

https://github.com/Packmoat/packmoat/security/advisories/new

This is the only way to report one. Do not open a public issue, pull request or discussion about a security problem.

Include:

- what you found and what it lets an attacker do;
- how to reproduce it;
- the version or commit you tested, and how you ran Packmoat.

Do not include real tokens, keys or customer data. Test only against a Packmoat server that you run yourself.

## Scope

In scope, for the newest release and `main`:

- the Packmoat server, and the `packmoat-admin` command;
- the container image (`ghcr.io/packmoat/packmoat-core`), including how it is built and signed;
- the Helm chart in `deploy/helm`;
- the deployment templates in `deploy/`: Docker Compose and Caddy, Azure Container Apps, Google Cloud Run and AWS ECS;
- the build and release workflows in `.github/`.

Examples: bypassing the cooldown or the internal-prefix rule, reading another organisation's data, using or guessing a token, a flaw that lets a revoked token work, an unsafe default in a template.

Out of scope:

- a problem in a third-party service or product that Packmoat talks to, such as nuget.org, Azure Artifacts, Microsoft sign-in, or your cloud provider. Report it to that vendor;
- a problem in a dependency, unless Packmoat uses it in a way that is exploitable. Report it upstream, and tell us if we are affected;
- a deployment you changed, or a setting the documentation tells you not to use;
- missing hardening that is not a vulnerability by itself, such as a missing security header with no attack, or the version number in a response;
- denial of service by sending a very large amount of traffic, and findings that come only from automated scanners with no working attack;
- social engineering, and physical attacks;
- any server that you do not run yourself.

If you are not sure, report it. We will tell you if it is out of scope.

## What happens next

We acknowledge your report within 5 business days, keep you informed while we work on a fix, and credit you in the advisory unless you ask us not to.

We cannot promise how long a fix takes. It depends on the problem. We will tell you what we plan and when we have decided.

## Disclosure

We ask you to keep the problem private until a fix is released, or until we agree a date with you.

If we have not released a fix 90 days after your report, you may publish your findings.

When we release a fix, we publish a GitHub security advisory and list it in [CHANGELOG.md](CHANGELOG.md).

## Supported versions

| Version | Security fixes |
|---|---|
| Newest release (currently 0.2.x; see [Releases](https://github.com/Packmoat/packmoat/releases)) | Yes, as a new patch release |
| `main` branch | Yes; fixes land here first |
| Any older release | No: upgrade to the newest release |

Before 1.0, only the newest minor release (today 0.2) is supported. When 0.3 is released, 0.2.x stops getting fixes.

How releases are numbered, and what may change before 1.0: [docs/versioning.md](docs/versioning.md). How to upgrade: [Upgrades and rollback](docs/operations.md#upgrades-and-rollback).
