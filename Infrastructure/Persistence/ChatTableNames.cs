namespace RePay.WhatsAppPoc.Services;

// A pooled PostgreSQL endpoint can reject the startup search_path parameter.
// Qualify each application table explicitly instead of relying on session state.
public static class ChatTableNames
{
    public static string Qualify(string? schema, string table)
    {
        if (table is not ("repay_conversations" or "repay_webhook_inbox" or "repay_transfer_reviews" or "repay_transfer_demo_notifications"))
            throw new ArgumentException("Unknown chat table.", nameof(table));
        if (string.IsNullOrEmpty(schema))
            return table;
        if (!System.Text.RegularExpressions.Regex.IsMatch(schema, @"\A[a-z][a-z0-9_]{0,62}\z"))
            throw new ArgumentException("Invalid chat schema.", nameof(schema));
        return $"\"{schema}\".\"{table}\"";
    }
}
