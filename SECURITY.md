# Security policy

## Reporting a vulnerability

Please do **not** report security problems in public issues.

Report them privately, either with GitHub's "Report a vulnerability" button on the Security tab of this repository,
or by e-mail to info@inasoft.ch. Please describe the problem, the affected version and, if possible, how to
reproduce it. We confirm the receipt within five working days and keep you informed about the fix.

## Supported versions

Security fixes are made for the latest release only. Official setups are signed by Inasoft Systems GmbH and are
published only under GitHub Releases (see "Official setups" in `README.md`).

## Scope and notes

- By default the server only listens on 127.0.0.1. If you open it to the network, enable the token
  (panel > Settings > Access) and use it only in trusted networks; the connection is plain HTTP.
- The server lets a connected client run Python code in Visual Components (`vc_run_python`). Connect only clients
  you trust. The read-only mode (panel > Settings) blocks all changing tools.
- `vc_connectivity` never accepts user names, passwords or key files; they are entered in Visual Components itself.
