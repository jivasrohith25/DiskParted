# Security and data-loss reports

Treat bugs that can **lose or corrupt data** like security issues.

- If you can, report them privately through GitHub's "Report a vulnerability" (Security tab) rather than a public issue.
- Include: the app version, Windows version, the pending-operation list, the log from the progress window, and
  `%TEMP%\DiskParted-errors.log` if it exists. Do **not** attach disk images that contain personal data.
- If a move was interrupted, keep `C:\ProgramData\DiskParted\move-journal.json`. Do not delete it, and do not
  format or repair the affected drive. Restarting the app offers to resume the move.

The app needs administrator rights by design. Never run builds of it from sources you do not trust.
