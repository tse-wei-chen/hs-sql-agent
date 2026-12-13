namespace HsSqlAgent.Server.Models;

/// <summary>First-party starting definitions; schema assumptions are advisory, not live database evidence.</summary>
public sealed record CustomToolTemplateDefinition(
    string Title,
    string RequiredSchema,
    PortableCustomToolDefinition Definition)
{
    internal static IReadOnlyList<CustomToolTemplateDefinition> GetCatalog() =>
    [
        Create("Find customer by ID", "customers(id [unique], name)",
            "find_customer", "Find a customer's name using its unique ID.", "Query",
            "SELECT id, name FROM customers WHERE id = {{customerId}}",
            Parameter("customerId", "number", "Customer ID")),
        Create("List orders for a customer", "orders(id, customer_id, status, total_amount)",
            "list_customer_orders", "List orders belonging to one customer.", "Query",
            "SELECT id, status, total_amount FROM orders WHERE customer_id = {{customerId}} ORDER BY id",
            Parameter("customerId", "number", "Customer ID")),
        Create("Count orders by status", "orders(status)",
            "count_orders_by_status", "Count orders matching one status.", "Query",
            "SELECT COUNT(*) AS order_count FROM orders WHERE status = {{status}}",
            Parameter("status", "string", "Order status")),
        Create("Customer order totals by status", "orders(customer_id, status, total_amount [numeric])",
            "summarize_customer_orders", "Summarize one customer's order amounts by status.", "Query",
            "SELECT status, SUM(total_amount) AS total_amount FROM orders WHERE customer_id = {{customerId}} GROUP BY status",
            Parameter("customerId", "number", "Customer ID")),
        Create("Update order status", "orders(id [unique], status)",
            "update_order_status", "Change the status of an order selected by its unique ID. Requires approval when executed.",
            "DML", "UPDATE orders SET status = {{status}} WHERE id = {{orderId}}",
            Parameter("status", "string", "New order status"),
            Parameter("orderId", "number", "Order ID")),
        Create("Add order note", "order_notes(order_id, note_text); other required columns must have defaults",
            "add_order_note", "Add a note to an order. Requires approval when executed.", "DML",
            "INSERT INTO order_notes (order_id, note_text) VALUES ({{orderId}}, {{note}})",
            Parameter("orderId", "number", "Order ID"),
            Parameter("note", "string", "Note text"))
    ];

    private static CustomToolTemplateDefinition Create(
        string title, string schema, string name, string description, string type, string sql,
        params PortableCustomToolParameter[] parameters) =>
        new(title, schema, new PortableCustomToolDefinition
        {
            Format = "hs-sql-agent.custom-tool",
            SchemaVersion = 1,
            Name = name,
            Description = description,
            Type = type,
            SqlTemplate = sql,
            Parameters = parameters
        });

    private static PortableCustomToolParameter Parameter(string name, string type, string description)
        => new() { Name = name, Type = type, Description = description };
}
