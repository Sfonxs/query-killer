public class SqlStatementClassifierTests
{
    private static readonly string[] Defaults = ["SELECT", "WITH"];

    [Theory]
    [InlineData("SELECT * FROM t", true)]
    [InlineData("select * from t", true)]
    [InlineData("   SELECT 1", true)]
    [InlineData("\n\t SELECT 1", true)]
    [InlineData("WITH cte AS (SELECT 1) SELECT * FROM cte", true)]
    [InlineData("/* comment */ SELECT 1", true)]
    [InlineData("/* a */ /* b */\n  SELECT 1", true)]
    [InlineData("-- comment line\nSELECT 1", true)]
    [InlineData("# mysql comment\nSELECT 1", true)]
    [InlineData("INSERT INTO t VALUES (1)", false)]
    [InlineData("UPDATE t SET x = 1", false)]
    [InlineData("DELETE FROM t", false)]
    [InlineData("REPLACE INTO t VALUES (1)", false)]
    [InlineData("UPSERT t (x) VALUES (1)", false)]
    [InlineData("SHOW PROCESSLIST", false)]
    [InlineData("SELECTOR FROM t", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    public void StartsWithAny_DefaultPrefixes_ReturnsExpected(string? sql, bool expected)
    {
        Assert.Equal(expected, SqlStatementClassifier.StartsWithAny(sql, Defaults));
    }

    [Fact]
    public void StartsWithAny_RespectsCustomPrefixes()
    {
        var prefixes = new[] { "INSERT" };
        Assert.True(SqlStatementClassifier.StartsWithAny("INSERT INTO t VALUES (1)", prefixes));
        Assert.False(SqlStatementClassifier.StartsWithAny("SELECT 1", prefixes));
    }

    [Fact]
    public void StartsWithAny_UnterminatedBlockComment_ReturnsFalse()
    {
        Assert.False(SqlStatementClassifier.StartsWithAny("/* unterminated SELECT 1", Defaults));
    }
}
