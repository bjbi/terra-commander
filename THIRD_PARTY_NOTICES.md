# Third-party notices

`body/` contains a modified copy of the protocol bot from
[rfffggg/terraria-bot](https://github.com/rfffggg/terraria-bot) (MIT License,
Copyright (c) 2026 terraria-bot contributors). Its license is kept verbatim in
[`body/LICENSE.upstream`](body/LICENSE.upstream).

Local changes in this repository:

- handshake protocol string updated from `Terraria319` to `Terraria329` for
  Terraria 1.4.6.2;
- the raw `STATE:` line now also includes read-only summaries of nearby NPCs,
  players and dropped items for the commander;
- a guard prevents the walker/miner from snapping to an uninitialised `(0, 0)`
  server position;
- diagnostics `BOT_DUMP_COLUMN` / `BOT_DUMP_GRID` (off by default).

Terraria is a trademark of Re-Logic. This project is an unofficial fan project,
not affiliated with or endorsed by Re-Logic or the rfffggg/terraria-bot
maintainers.
