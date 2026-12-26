# YABT review scheduling

Richard confirmed this workflow on 26 December 2026 for YABT development.
It applies when a previously authorized Fable review is still outstanding
and a confirmed quota limit prevents it from running.

The responsible chat follows the `claude-review` quota procedure. It
schedules and verifies one local Codex follow-up at the next effective
reset, reusing an existing task. It considers the five-hour, weekly and
any other active limits, then reports the time or blocker to A2A.
If a limit persists, the next reset replaces the old follow-up.

Before resuming automatically, recheck authorization, the exact digest,
available quota, subscription coverage and delivery history. If delivery
is uncertain, schedule a status check only and reconcile the original
session. Never repeat a possible submission. A schedule grants no
additional access, permission to share material or approval to incur
charges.
