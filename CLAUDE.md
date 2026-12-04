# Rules for this repository

## No customer or project data in the source

Feedback and specs for this MCP server often come from customer projects (simulations built for a project). Turn them into
GENERAL rules only. The source (C# code, tool descriptions, `known_pitfalls.json`, `Recipes.md`, tests, installer) must
never contain:

- project numbers or customer names
- names of components, nodes, parts, properties or signals from a customer layout
- IP addresses, ports, file paths or values from a customer project

Write every example generically (e.g. `Link1`, `Length`, "a door moved by srv.move", "a PLC status property").
The same project never comes back, so specific examples have no value anyway. Before committing, search the diff for
the project numbers and names of the report you worked from.

The pre-push check `.githooks/pre-push-check.ps1` (enabled with `git config core.hooksPath .githooks`) stops pushes
with private addresses, personal paths, e-mail addresses, secrets and the local patterns in
`.git/info/forbidden-patterns.txt`. Add the project numbers and names of a new report to that local file; never put
them into the repository. Do not bypass the check with `--no-verify`.
