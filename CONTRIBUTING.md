# Contributing

Thank you for helping to improve MCP by Inasoft. Bug reports, test results and ideas are welcome as issues.

## Contributor licence agreement (CLA)

MCP by Inasoft is offered under the AGPL and under a commercial licence (see `COMMERCIAL-LICENSE.md`). So that
contributions can be used in both, every pull request needs the contributor's agreement to these terms:

> **Draft, to be reviewed by a lawyer before publication.**
>
> 1. You grant Inasoft Systems GmbH a perpetual, worldwide, non-exclusive, royalty-free, irrevocable licence to use,
>    copy, modify, sublicense and distribute your contribution, under the AGPL and under other licence terms,
>    including commercial ones.
> 2. You confirm that the contribution is your own work, or that you have the right to submit it under these terms, and
>    that it does not contain code or data from third parties under incompatible terms.
> 3. You keep the copyright to your contribution and may use it elsewhere.

You agree by confirming the CLA in the pull request (the CLA assistant asks you once).

## Check before every push

The repository contains a pre-push check (`.githooks/pre-push-check.ps1`) that stops a push with private network
addresses, personal paths, e-mail addresses, secrets or project-specific patterns. Enable it once per clone:

```
git config core.hooksPath .githooks
```

Patterns for your own project numbers or customer names go into `.git/info/forbidden-patterns.txt` (one regular
expression per line). That file stays on your computer. Check the whole working tree by hand with
`.githooks\pre-push-check.ps1 -All`.

## Rules for contributions

- **No customer or project data.** Never add project numbers, customer names, names of components, nodes, properties
  or signals from a customer layout, IP addresses, paths or values from a project. Write every example generically
  (e.g. `Link1`, `Length`, "a door moved by srv.move").
- **No files from Visual Components** (libraries, help texts, models) in the repository.
- New tools or changes need a check in `tests/regression.ps1` that runs against a real Visual Components instance.
- New source files start with the licence header used in the existing files.
