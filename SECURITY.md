# Security

## Reporting a vulnerability

Please **do not open a public issue**. Report vulnerabilities privately:

- on GitHub: [private vulnerability report](https://github.com/ict-baden/vorrat/security/advisories/new)
- without a GitHub account: by email to [security@ict-baden.de](mailto:security@ict-baden.de) (policy: <https://ict-baden.de/en/security/>)

It helps to know the affected version, the steps to reproduce and the possible impact.

## What to expect

| Step | Time |
|---|---|
| Acknowledgement | 3 business days |
| Assessment | 10 business days |
| Fix | as soon as possible, depending on severity |

We publish fixed vulnerabilities as a GitHub security advisory and credit you as the finder if you wish.

## Supported versions

Security fixes are provided for the **latest released version**. Customers with a support contract also receive them for the previous major version until twelve months after its successor appears, and get security information in advance.

## Security design

Vorrat keeps the management and the access for Windows computers on separate addresses, see [Installation](docs/installation.md#two-addresses). How it protects cookies, packages and secrets is described in [ARCHITEKTUR.md](ARCHITEKTUR.md) (sections 4 and 5, in German).
