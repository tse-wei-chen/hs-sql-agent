# Custom SQL Tool portability (develop)

The Admin UI supports a versioned JSON document for one saved custom SQL tool. Export from the tool list exports the saved editable draft, not unsaved changes. Export from revision history exports that exact immutable revision, not the current draft. A missing revision returns 404. Neither export contains a database binding, database connection, key, permission grant, local record ID, revision ID, status, timestamps or actor.

## Portable format v1

```json
{
  "format": "hs-sql-agent.custom-tool",
  "schemaVersion": 1,
  "name": "find_order",
  "description": "Find one order by ID",
  "type": "Query",
  "sqlTemplate": "SELECT id FROM orders WHERE id = {{orderId}}",
  "parameters": [
    { "name": "orderId", "type": "number", "description": "Order identifier" }
  ]
}
```

The definition uses the existing SQL template parameter types (string, number, boolean). The SQL template and descriptions are operator-authored text and can contain sensitive data, so review the file before sharing; export does not claim to redact embedded literals. Version 1 accepts Query or DML, up to 128 Ki UTF-16 code units of SQL, 100 parameters, 100 characters per tool/parameter name and 500 characters per description. Import request size is capped at 2 MiB by the standalone MVC action. Built-in MCP names cannot be imported. Unknown properties are rejected by the portable DTOs. Existing invalid/oversized drafts may not be exportable.

## API and Studio

- GET /api/CustomSqlTool/{id}/export — requires /runtime/custom-tools.view.
- GET /api/CustomSqlTool/{id}/export?revisionId=123 — same permission, exact owned revision.
- POST /api/CustomSqlTool/import — requires /runtime/custom-tools.create, JSON body with dbManagementId (destination local ID) and definition (the document above).

Import validates the destination database metadata, renders the placeholders using the existing validation renderer, and compiles against the destination dialect and current security policy using the same definition validation as publication. No target connection is opened, SQL executed, DML approved or committed. Valid imports always create a new Draft with a new local identity and an audit record. Existing definitions are never replaced, even if names match. Drafts can share a name; the existing publication identity conflict check still applies. Import is not idempotent or a synchronization/merge operation. Test and review the saved draft and publication impact before explicitly publishing; MCP key grants and runtime approvals remain separate. Imported DML is not automatically approved or exposed.

The UI supports loading a JSON file or pasting the document and explicitly selecting the destination database. Saved draft/revision exports use the server representation, not editable UI state. Import does not replace the editor's unsaved state.

No database migration, new MCP tool, new permission key, changes to the public service interface, bulk import, signing, GitOps reconciliation, or automatic deployment is introduced by this contract.
