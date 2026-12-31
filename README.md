# Payments Ledger

**English** | [Português](README.pt-BR.md)

A digital wallet built on a double-entry ledger, focused on consistency, idempotency and auditability.

> **Status:** planning. Nothing is implemented yet; this README describes the intended design.

## Problem

Money has to move between accounts without a cent being lost, duplicated or left unexplained, even when requests are retried, arrive at the same time or fail halfway.

## Engineering challenges

- **Consistency:** every transaction balances to zero, and entries are never edited or deleted
- **Idempotency:** repeating a request never moves the money twice
- **Concurrency:** simultaneous transfers cannot overdraw an account
- **Reconciliation:** differences against an external statement are detected and explained

## Planned scope

- **Front end:** balances, statements, transfers and a reconciliation view
- **Back end:** double-entry ledger, idempotent API, concurrency control, reliable event publishing
- **Infrastructure:** separate environments, secret management, tested backup and restore

**Out of scope:** real money, real payment providers and regulatory compliance.

## Stack

| Area | Choice |
|---|---|
| Front end | React, TypeScript |
| Back end | C#, .NET |
| Database | PostgreSQL |
| Infrastructure | Docker Compose on a single VPS, provisioned with Ansible |

## Roadmap

- [ ] Requirements, architecture and first decision records
- [ ] Ledger core with balance rules and tests
- [ ] Transfer API with idempotency and concurrency tests
- [ ] Web app
- [ ] Reconciliation
- [ ] Deployment, plus backup and restore drill
