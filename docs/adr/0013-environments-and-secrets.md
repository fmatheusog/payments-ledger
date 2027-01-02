# 0013: Three environments, and no secret in the repository

**Status:** Proposed

## Context

The same containers run on the machine of whoever tries the project, in CI and on a server prepared by Ansible. The first has to work with one command. The last must not accept known passwords.

## Decision

| Environment | Data | Passwords |
|---|---|---|
| Local | Fictional, from the seed | Defaults in `compose.yaml`, with names that say "local" |
| CI | The same, recreated on every run | The same defaults. The playbook test generates random ones |
| Server | Fictional, from the seed | Required variables. The playbook stops if one is missing or equal to a local default |

- There are three secrets: the passwords of the superuser, of `ledger_owner` and of `ledger_app`.
- Each container receives only what it needs. The application receives only the password of `ledger_app`. The container that prepares the database receives the ones of the owner, for the structure and the accounts, and of `ledger_app`, to post the seed. Then it ends.
- On the server, the playbook writes the secrets in a file that only the administrator can read. Whoever runs the playbook keeps them in Ansible Vault, outside this repository.
- Configuration changes by environment variable. The code never asks in which environment it is running.
- CI has no secret and only read permission, so it is safe to run with code from a fork.
- CI looks for secrets in the whole history, not only in the last commit.

## Alternatives

- **A secret manager, such as HashiCorp Vault:** rotation and audit, but it is a larger system than this one, and needs its own first secret.
- **No defaults, not even locally:** more uniform, but the first command of a visitor would fail.
- **Secrets as files mounted in the containers:** they do not appear in `docker inspect`. It is a good next step for a shared server. On this one, whoever can use Docker already has full access.

## Consequences

- Changing a database password takes two steps, in PostgreSQL and in the variables. The guide of the playbook explains them.
- The local passwords are public. This is acceptable because the ports accept connections only from the machine itself and the data is fictional.
