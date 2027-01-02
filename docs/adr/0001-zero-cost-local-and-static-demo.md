# 0001: Zero cost, local system and static demo

**Status:** Proposed

## Context

This is a personal project with no budget. It has to show how a system that moves money is built, tested, installed and recovered, and a visitor should understand it without installing anything.

A public version of the full system would need a server, and it would let anyone write to a shared ledger.

## Decision

- Use only services that cannot charge: no card on file and no free trial.
- The full system runs locally with one Docker Compose command, at `http://localhost:4231`.
- The public demo is a static site on GitHub Pages, published right after the concurrency milestone and extended later. It shows responses recorded from real runs and says so on every screen ([ADR 0011](0011-recorded-tour.md)).
- An Ansible playbook installs the same containers on a Debian server. CI runs it twice against a container: the first run must produce a healthy system, and the second must change nothing.
- On the server, ports stay open only on the machine itself, reachable through an SSH tunnel, because there is no real login ([ADR 0010](0010-session-without-password.md)).
- CI uses the standard GitHub runners, free for public repositories.

## Alternatives

- **A small rented server:** a live demo, but with a monthly cost, maintenance and a ledger open to strangers.
- **Free application hosting:** the terms change often, a sleeping service makes a poor first impression, and free databases often expire.
- **The .NET runtime in the browser:** could run part of the C# code, but not PostgreSQL, where the guarantees of this project are.

## Consequences

- The demo cannot prove the guarantees. The tests in CI are the evidence, and the demo links to them.
- The playbook test does not prove DNS, TLS certificates or behavior on real hardware.
