# Changelog

All notable changes are listed here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow [docs/versioning.md](docs/versioning.md).

## [Unreleased]

## [0.2.0] - 2026-12-23

### Changed

- Npgsql 11 (from 10). `PACKMOAT_DB` now refuses a `Multiplexing` option whatever its value, since Npgsql 11 removed it; `Multiplexing=true` was already refused. If your connection string says `Multiplexing=false`, delete that option before you upgrade.
- Updated dependencies to their newest patch and minor releases: ASP.NET Core and Microsoft.Data.Sqlite 10.0.16, and Microsoft.IdentityModel.Validators 8.25.0. No other setting, command or database change.

### Security

- Microsoft.Bcl.Cryptography 10.0.16, which fixes a high-severity advisory (GHSA-jhxf-6qff-p2jg) in the 10.0.2 that the token validation library brought in.

## [0.1.0] - 2026-11-17

First public release.

### Added

- A NuGet proxy that holds back package versions newer than a cooldown, with waivers per organisation, and tokens for restores.
- SQLite or PostgreSQL storage; expand-only database updates; `packmoat-admin` for setup, migrations and checks.
- Deployment kits: one server (Docker Compose and Caddy), Kubernetes (Helm chart, from a clone) and Azure Container Apps.
- A signed image for linux/amd64 and linux/arm64, with an SBOM per platform and build provenance.
- A specification with shared test cases ([spec/](spec/README.md)).
