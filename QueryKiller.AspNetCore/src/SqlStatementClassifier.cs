public static class SqlStatementClassifier
{
    public static bool StartsWithAny(string? sql, IEnumerable<string> prefixes)
    {
        if (string.IsNullOrWhiteSpace(sql)) return false;

        var stripped = StripLeadingNoise(sql);
        if (stripped.Length == 0) return false;

        foreach (var prefix in prefixes)
        {
            if (string.IsNullOrWhiteSpace(prefix)) continue;

            if (stripped.Length < prefix.Length) continue;
            if (!stripped.AsSpan(0, prefix.Length).Equals(prefix.AsSpan(), StringComparison.OrdinalIgnoreCase)) continue;

            // Make sure the prefix is a whole keyword (not "SELECTOR" matching "SELECT").
            if (stripped.Length == prefix.Length) return true;
            var nextChar = stripped[prefix.Length];
            if (!char.IsLetterOrDigit(nextChar) && nextChar != '_') return true;
        }

        return false;
    }

    private static string StripLeadingNoise(string sql)
    {
        var idx = 0;
        while (idx < sql.Length)
        {
            // Skip whitespace.
            if (char.IsWhiteSpace(sql[idx]))
            {
                idx++;
                continue;
            }

            // Skip /* ... */ block comments (possibly nested? MySQL/SingleStore doesn't nest, but be safe).
            if (idx + 1 < sql.Length && sql[idx] == '/' && sql[idx + 1] == '*')
            {
                var end = sql.IndexOf("*/", idx + 2, StringComparison.Ordinal);
                if (end < 0) return string.Empty;
                idx = end + 2;
                continue;
            }

            // Skip -- ... line comments (require the dashes to be followed by whitespace per SQL standard).
            if (idx + 2 < sql.Length && sql[idx] == '-' && sql[idx + 1] == '-' && (char.IsWhiteSpace(sql[idx + 2]) || sql[idx + 2] == '\n'))
            {
                var nl = sql.IndexOf('\n', idx);
                if (nl < 0) return string.Empty;
                idx = nl + 1;
                continue;
            }

            // Skip # ... line comments (MySQL extension).
            if (sql[idx] == '#')
            {
                var nl = sql.IndexOf('\n', idx);
                if (nl < 0) return string.Empty;
                idx = nl + 1;
                continue;
            }

            break;
        }

        return idx >= sql.Length ? string.Empty : sql[idx..];
    }
}
