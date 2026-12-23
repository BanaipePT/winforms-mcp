# Focused UI inspection with Graphify

Prefer `winforms_query_ui` for routine inspection. Use `pid` and an
`automationId`, or reuse an `elementId` from the current session.
Defaults are depth 1 and 5 nodes, capped at depth 3 and 10 nodes.
The response contains the selected root and compact nodes with parent IDs.
Geometry and nested arrays are omitted. Reuse IDs with existing interaction
and property tools.

Pass an absolute `graphPath` and exact `symbol` to include source definitions
and incident relations. The symbol defaults to the automation ID.
Ambiguity, missing coverage and truncation are explicit.
Static source evidence does not establish a runtime event binding.

Indexes are cached by file timestamp and size, with at most four indexes.
Both Graphify `edges` and `links` formats are supported.
An unavailable index does not prevent live UI inspection.

The original `winforms_get_element_tree` retains its response shape.
Its element count now includes nested nodes. Depth is bounded to 8 and
the node count to 100. Use it when the complete hierarchy is necessary.

From GestaoPlantacoes, use `fg.cmd --repo winforms index`, `trace` and
`evidence` to navigate this server's source.
Build and tests use `fg.cmd dev winforms-build` and
`fg.cmd dev winforms-test`, with complete logs saved locally.
Run `fg.cmd dev winforms-probe --pid <pid> --control <automationId>`
to check the new server through the real MCP protocol before activation.
