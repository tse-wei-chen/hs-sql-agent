# Custom SQL Tool templates (develop)

Choose **Import or use template** in Custom Tools, inspect the SQL and schema assumptions, then select **Use this template** to copy a portable definition into the editable import JSON. Adapt the table/column names, descriptions and parameters to your database. Select the destination explicitly and create the imported draft. A template selection alone never writes to the Admin Store or executes SQL. Test the saved draft and review publication impact before publishing.

| Template | Operation | Assumed schema |
| --- | --- | --- |
| Find customer by ID | Query | customers(id unique, name) |
| List orders for a customer | Query | orders(id, customer_id, status, total_amount) |
| Count orders by status | Query | orders(status) |
| Customer order totals by status | Query | orders(customer_id, status, total_amount numeric) |
| Update order status | DML | orders(id unique, status) |
| Add order note | DML | order_notes(order_id, note_text); other required columns have defaults |

These are examples, not a generated database schema or a declaration of target permissions. The schema labels are advisory; import checks SQL grammar, parameter shape, destination dialect and current policy, not the existence, types or uniqueness of actual target columns. The DML examples remain subject to explicit publication, MCP grants, preview, approval and commit-time revalidation. The selective predicate is not proof of a single affected row unless the target enforces uniqueness. No templates are automatically installed, published or granted to keys.

Headless consumers can use GET /api/CustomSqlTool/templates with the existing custom-tools.view permission. Each entry exposes title, requiredSchema and a portable definition; send only definition and the chosen local dbManagementId to POST /api/CustomSqlTool/import. There is no new create-from-template API and no new MCP tool. See [portable definitions](custom-tool-portability.md). The catalog belongs to the application build; importing does not establish any synchronization relationship with a template. Changes to a future catalog cannot modify existing drafts or revisions.
