# 0010: Real permissions, simulated login

**Status:** Proposed

## Context

A wallet has an owner. Without knowing who is asking, there is no "my account", no one to register in a transaction, and no difference between a customer and an operator. But a login with passwords would be a barrier for visitors, and its code has nothing to do with the main challenge.

## Decision

Separate two questions that are often mixed:

- **Who are you?** Simulated. The entry page lists the fictional customers and the operator, and the visitor chooses one.
- **What can you do?** Real. The choice creates a session with the cookie authentication of ASP.NET Core, and each endpoint requires a role.

The rules are:

- A customer uses only the account of the session. No request has a field for the account that pays.
- The operator sees every transaction and resolves differences, but cannot make a transfer for a customer.
- Each transaction records who made it.
- The cookie is encrypted, not readable by scripts (`HttpOnly`) and `SameSite=Strict`. Its name belongs to this project, because all the ports of `localhost` share cookies.
- Requests that change something are refused if the `Origin` is missing or unknown. This includes entering. The automatic protection of ASP.NET Core 11 applies only to forms, and browsers treat all ports of `localhost` as the same site, so this check is ours. The address of the development server is accepted only by the development configuration.

**Two tabs.** The cookie is shared by all tabs. A visitor can have Ana in one tab and enter as Bruno in another. Confirming a transfer in the first tab would then move money of Bruno. So the page sends, in every request, who it is showing, in the header `Expected-Actor`. If it is not the one in the session, the API answers 409 `session_changed` before doing anything, and the page says who is there now. Requests that move money are refused without this header. It never gives permission: the account always comes from the session.

## Alternatives

- **No identity at all, with the account as a parameter:** the simplest, but anyone could take money from any account, and the project would teach the wrong thing.
- **ASP.NET Core Identity with passwords:** realistic, but adds tables, pages and recovery flows, and a visitor would type a password published in the README.
- **An identity server, such as Keycloak:** what a company would use, at the price of one more container larger than the system.
- **Row-level security in PostgreSQL:** would also enforce in the database who reads what. It was left out because the guarantees in the database are already about the money, and a second subject would make both harder to explain.

## Consequences

- Anyone who opens the system can be anyone. This is acceptable only with fictional data and with the ports closed to other machines.
- Replacing it with a real login changes the session endpoint. The permissions and their tests stay.
- The keys that encrypt the cookie are not kept, so restarting the process ends the sessions. Entering again takes one click.

## References

- [Cookie authentication without Identity](https://learn.microsoft.com/aspnet/core/security/authentication/cookie)
- [Request forgery protection in ASP.NET Core 11](https://learn.microsoft.com/aspnet/core/security/anti-request-forgery?view=aspnetcore-11.0)
