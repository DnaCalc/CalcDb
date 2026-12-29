# Reference ACE 16 Oracle Probe Templates

Uncompiled C# `ICard` probe templates (`RQ117`–`RQ143`, `RQ149`) covering common DAO, ADO, SQL, DDL, and expression `NotModelled.*` areas (population/counts, positions, movement, `Find`/`Seek`, `QueryDef.Fields`, `Field.Properties`, binary `GetRows`, nullable/standalone `UNIQUE`, and parameter type tags).

These files are **not** compiled by `CalcDb.slnx` and have **no** retained evidence in `evidence/` or `probes/`. To use any template:

1. Copy the desired card(s) into `tools/CalcDb.Probes/Cards/` on a `CalcDb-probe` branch.
2. Review and adapt the card for the specific hypothesis and controls you want to test.
3. Generate questions via `calcdb-probes generate --card <card>`, freeze any new inputs via `calcdb-oracle freeze --name`, and capture fresh sealed ACE 16 evidence on Windows before changing production code.
