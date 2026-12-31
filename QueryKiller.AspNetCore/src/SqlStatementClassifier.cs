public static class SqlStatementClassifier
{
    // Whether a statement is a read that may be killed, which its main keyword decides: the first word, or after WITH the
    // SELECT, INSERT, ... that follows the common table expressions. What comes after it doesn't count: INSERT ... WITH
    // ... SELECT is a write. Null when the text ends (SHOW PROCESSLIST cuts it) or makes no sense before that keyword.
    public static bool? IsKillable(string? sql, IReadOnlyCollection<string> killableKeywords)
    {
        if (string.IsNullOrWhiteSpace(sql)) return false;

        var afterWith = false;
        var depth = 0; // of brackets, only counted after WITH
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            var next = i + 1 < sql.Length ? sql[i + 1] : '\0';

            if (c == '/' && next == '*')
            {
                // The database may execute what's in /*! ... */.
                if (i + 2 < sql.Length && sql[i + 2] == '!') return null;

                var end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0) return null;
                i = end + 2;
            }
            else if (c == '#' || (c == '-' && next == '-' && i + 2 < sql.Length && char.IsWhiteSpace(sql[i + 2])))
            {
                var end = sql.IndexOf('\n', i);
                if (end < 0) return null;
                i = end + 1;
            }
            else if (c is '\'' or '"' or '`')
            {
                // A doubled quote is read as the end of one string and the start of another, which comes down to the same.
                i++;
                while (i < sql.Length && sql[i] != c) i += sql[i] == '\\' && c != '`' ? 2 : 1;
                i++;
            }
            else if (IsWordCharacter(c))
            {
                var start = i;
                while (i < sql.Length && IsWordCharacter(sql[i])) i++;
                var mayBeCut = i == sql.Length;
                if (afterWith && (depth != 0 || mayBeCut)) continue;

                var word = sql[start..i].ToUpperInvariant();
                if (afterWith)
                {
                    if (word == "SELECT") return true;
                    if (word is "INSERT" or "REPLACE" or "UPDATE" or "DELETE") return false;
                }
                else if (mayBeCut)
                {
                    return killableKeywords.Any(k => k.StartsWith(word, StringComparison.OrdinalIgnoreCase)) ? null : false;
                }
                else
                {
                    if (!killableKeywords.Contains(word, StringComparer.OrdinalIgnoreCase)) return false;
                    if (word != "WITH") return true;
                    afterWith = true;
                }
            }
            else
            {
                if (afterWith && c == '(') depth++;
                else if (afterWith && c == ')') depth--;
                // Nothing else belongs between the brackets and names we skip.
                else if (depth == 0 && c != '(' && c != ',' && !char.IsWhiteSpace(c)) return null;
                i++;
            }
        }

        return null;
    }

    // What an unquoted name can hold. U+FFFD, for a character that the database cut in half, is one of them.
    private static bool IsWordCharacter(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '$' or > '\x7f';
}
