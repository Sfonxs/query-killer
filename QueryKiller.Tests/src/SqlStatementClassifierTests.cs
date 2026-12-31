using System.Diagnostics;

public class SqlStatementClassifierTests
{
    private static readonly string[] Defaults = ["SELECT", "WITH"];

    [Theory]
    [InlineData("SELECT * FROM t")]
    [InlineData("select * from t")]
    [InlineData("   SELECT 1")]
    [InlineData("\n\t SELECT 1")]
    [InlineData("SELECT(1)")]
    [InlineData("SELECT`a` FROM t")]
    [InlineData("SELECT/**/1")]
    [InlineData("SELECT '")] // unterminated, but after the keyword
    // Comments
    [InlineData("/* comment */ SELECT 1")]
    [InlineData("/* a */ /* b */\n  SELECT 1")]
    [InlineData("/**/SELECT 1")]
    [InlineData("/* a /* b */ SELECT 1")] // they don't nest
    [InlineData("/* INSERT ' */ SELECT 1")]
    [InlineData("/*+ hint */ SELECT 1")]
    [InlineData("-- comment line\nSELECT 1")]
    [InlineData("--\nSELECT 1")]
    [InlineData("# mysql comment\nSELECT 1")]
    [InlineData("/* a */ -- b\n # c\n SELECT 1")]
    // Brackets
    [InlineData("(SELECT 1)")]
    [InlineData("((SELECT 1) UNION (SELECT 2))")]
    [InlineData("(SELECT 1 AS a) UNION ALL (SELECT 1) ORDER BY a LIMIT 1")]
    [InlineData(" ( \n /*x*/ SELECT 1 )")]
    // Reads, whatever else they contain
    [InlineData("SELECT 1, ' INSERT INTO t '")]
    [InlineData("SELECT /* INSERT */ 1")]
    [InlineData("SELECT /*+ MAX_EXECUTION_TIME(1000) */ 1")]
    [InlineData("SELECT WITH(leaf_pushdown=true) 1")]
    [InlineData("SELECT REPLACE('a', 'b', 'c')")]
    [InlineData("SELECT id FROM t WHERE id = 1 FOR UPDATE")]
    [InlineData("SELECT id FROM t LOCK IN SHARE MODE")]
    [InlineData("SELECT 1 INTO OUTFILE '/tmp/o'")]
    [InlineData("SELECT 1 INTO DUMPFILE '/tmp/d'")]
    [InlineData("SELECT 1 INTO @v")]
    [InlineData("SELECT 1 AS n INTO t")]
    [InlineData("SELECT 1 INTO S3 'b/x' CONFIG '{}' CREDENTIALS '{}'")]
    // WITH
    [InlineData("WITH cte AS (SELECT 1) SELECT * FROM cte")]
    [InlineData("with cte as (select 1) select * from cte")]
    [InlineData("WITH x AS(SELECT 1)SELECT 1")]
    [InlineData("WITH RECURSIVE x AS (SELECT 1 AS n UNION ALL SELECT n+1 FROM x WHERE n<3) SELECT n FROM x")]
    [InlineData("WITH x AS (SELECT 1 AS n), y AS (SELECT n+1 AS m FROM x) SELECT m FROM y")]
    [InlineData("WITH x(a, b) AS (SELECT 1, 2) SELECT a, b FROM x")]
    [InlineData("WITH x AS (WITH z AS (SELECT 1 AS n) SELECT n FROM z) SELECT n FROM x")]
    [InlineData("(WITH x AS (SELECT 1 AS n) SELECT n FROM x)")]
    [InlineData("WITH x AS (SELECT 1 AS n) SELECT n FROM x INTO OUTFILE '/tmp/w'")]
    [InlineData("((WITH x AS (SELECT 1 AS n) SELECT n FROM x) UNION (SELECT 2))")]
    [InlineData("/* a */ WITH /* b */ x AS (SELECT 1) -- INSERT\n # DELETE\n SELECT n FROM x")]
    [InlineData("WITH x AS (SELECT 1 AS n) SELECT REPLACE('a', 'b', 'c'), INSERT('abc', 1, 1, 'z') FROM x")]
    [InlineData("WITH x AS (SELECT REPLACE(a, 'b', 'c') FROM t) SELECT * FROM x FOR UPDATE")]
    // Names and strings that hold keywords, brackets and quotes
    [InlineData("WITH `insert` AS (SELECT 1 AS n) SELECT n FROM `insert`")]
    [InlineData("WITH ` INSERT ``) INSERT \\` AS (SELECT 1) SELECT 1")]
    [InlineData("WITH `a)` AS (SELECT 1 AS n, ') INSERT' AS t) SELECT n FROM `a)`")]
    [InlineData("WITH x AS (SELECT 'it''s ) INSERT', 'it\\'s ) INSERT', 'c:\\\\') SELECT 1")]
    [InlineData("WITH x AS (SELECT \"a \"\" ) INSERT\", \"a \\\" ) INSERT\", \"')\") SELECT 1")]
    [InlineData("WITH x AS (SELECT '-- ', '#', '/*') SELECT 1")]
    [InlineData("WITH x AS (SELECT 1 /* ') INSERT */ -- ') INSERT\n # ') INSERT\n ) SELECT 1")]
    [InlineData("WITH x AS (SELECT 5--1, 2-1, 4/2, a->'$.b' FROM t) SELECT 1")]
    [InlineData("WITH insert_x AS (SELECT 1), xdelete AS (SELECT 1), update$ AS (SELECT 1) SELECT 1")]
    [InlineData("WITH insert\u00e9 AS (SELECT 1), delete\U0001F600 AS (SELECT 1) SELECT 1")]
    public void Read_Is_Killable(string sql)
    {
        Assert.True(SqlStatementClassifier.IsKillable(sql, Defaults));
    }

    [Theory]
    [InlineData("INSERT INTO t VALUES (1)")]
    [InlineData("UPDATE t SET x = 1")]
    [InlineData("DELETE FROM t")]
    [InlineData("REPLACE INTO t VALUES (1)")]
    [InlineData("UPSERT t (x) VALUES (1)")]
    [InlineData("SHOW PROCESSLIST")]
    [InlineData("COMMIT")]
    [InlineData("CALL slow(5)")]
    [InlineData("ECHO slow(5)")]
    [InlineData("SET @a = (SELECT 1)")]
    [InlineData("DO SLEEP(1)")]
    [InlineData("EXPLAIN SELECT 1")]
    [InlineData("PROFILE SELECT 1")]
    [InlineData("PROFILE INSERT INTO t SELECT 1")]
    [InlineData("CREATE TABLE t AS SELECT 1")]
    [InlineData("CREATE TABLE t AS WITH x AS (SELECT 1) SELECT 1")]
    [InlineData("OPTIMIZE TABLE t FULL")]
    [InlineData("BEGIN INSERT INTO t SELECT 1; END")]
    [InlineData("TABLE t")]
    [InlineData("VALUES (1)")]
    [InlineData("LOAD DATA INFILE '/x' INTO TABLE t")]
    [InlineData("SELECTOR FROM t")]
    [InlineData("SELECT_1 FROM t")]
    [InlineData("(INSERT INTO t SELECT 1)")]
    [InlineData("(DELETE FROM t WHERE id = 1)")]
    [InlineData("INSERT INTO t (SELECT 1)")]
    [InlineData("/* SELECT */ INSERT INTO t SELECT 1")]
    [InlineData("INSERT INTO t WITH x AS (SELECT 1 AS n) SELECT n FROM x")]
    [InlineData("INSERT INTO t (a, b) WITH x AS (SELECT")]
    [InlineData("WITH x AS (SELECT 1 AS n) INSERT INTO t SELECT n FROM x")]
    [InlineData("with x as (select 1 as n) insert into t select n from x")]
    [InlineData("WITH x AS (SELECT 1 AS n) INSERT INTO t (id, v) SELECT 1, n FROM x")]
    [InlineData("WITH x AS (SELECT 1 AS n) INSERT IGNORE INTO t SELECT n FROM x")]
    [InlineData("WITH x AS (SELECT 1 AS n) REPLACE INTO t SELECT n FROM x")]
    [InlineData("WITH x AS (SELECT 1 AS n) UPDATE t JOIN x ON t.id = 3 SET t.v = x.n")]
    [InlineData("WITH x AS (SELECT 1 AS n) UPDATE t SET v = (SELECT n FROM x)")]
    [InlineData("WITH x AS (SELECT 1 AS n) DELETE FROM t WHERE v > (SELECT n FROM x)")]
    [InlineData("WITH x AS (SELECT 1 AS n) DELETE t FROM t JOIN x ON t.v > x.n")]
    [InlineData("WITH RECURSIVE x AS (SELECT 1 AS n UNION ALL SELECT n+1 FROM x WHERE n<3) INSERT INTO t SELECT n FROM x")]
    [InlineData("WITH x AS (SELECT 1 AS n), y AS (SELECT n+1 AS m FROM x) INSERT INTO t SELECT m FROM y")]
    [InlineData("WITH x(a, b) AS (SELECT 1, 2) INSERT INTO t SELECT b, a FROM x")]
    [InlineData("(WITH x AS (SELECT 1 AS n) INSERT INTO t SELECT n FROM x)")]
    [InlineData("WITH `select` AS (SELECT 1) INSERT INTO t SELECT 1")]
    [InlineData("WITH `a) SELECT ` AS (SELECT ') SELECT ') /* SELECT */ INSERT INTO t SELECT 1")]
    [InlineData("WITH x AS (SELECT '\\') SELECT ', ''') SELECT ') INSERT INTO t SELECT 1")]
    [InlineData("WITH select_x AS (SELECT 1), xselect AS (SELECT 1), select$ AS (SELECT 1) INSERT INTO t SELECT 1")]
    [InlineData("WITH select\u00e9 AS (SELECT 1), select\U0001F600 AS (SELECT 1) INSERT INTO t SELECT 1")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Anything_Else_Is_Not_Killable(string? sql)
    {
        Assert.False(SqlStatementClassifier.IsKillable(sql, Defaults));
    }

    [Theory]
    // Cut in a comment, a string, a name or brackets
    [InlineData("/* unterminated SELECT 1")]
    [InlineData("/*")]
    [InlineData("/")]
    [InlineData("/* a */")]
    [InlineData("-- unterminated SELECT 1")]
    [InlineData("--")]
    [InlineData("# unterminated SELECT 1")]
    [InlineData("((")]
    [InlineData("WITH ")]
    [InlineData("WITH `x) SELECT 1")]
    [InlineData("WITH x AS (SELECT 1")]
    [InlineData("WITH x AS (SELECT 'a) SELECT 1")]
    [InlineData("WITH x AS (SELECT \"a) SELECT 1")]
    [InlineData("WITH x AS (SELECT 'a\\")]
    [InlineData("WITH x AS (SELECT 1 /* ) SELECT 1")]
    [InlineData("WITH x AS (SELECT 1 -- ) SELECT 1")]
    [InlineData("WITH x AS (SELECT 1)")]
    [InlineData("WITH x AS (SELECT 1), ")]
    // Cut in a word: select could be the start of select_x
    [InlineData("SEL")]
    [InlineData("SELECT")]
    [InlineData("WITH")]
    [InlineData("WITH x AS (SELECT 1), select")]
    [InlineData("WITH x AS (SELECT 1), insert")]
    // Cut in a character
    [InlineData("WITH x AS (SELECT 1), select\uFFFD")]
    [InlineData("WITH x AS (SELECT 'a\uFFFD")]
    // The database may execute these comments
    [InlineData("/*! INSERT INTO t */ SELECT 1")]
    [InlineData("/*!50000 SELECT */ 1")]
    [InlineData("/*!99999 INSERT INTO t */ SELECT 1")]
    [InlineData("WITH x AS (SELECT 1 AS n) /*! INSERT INTO t */ SELECT n FROM x")]
    // No SELECT or write follows the common table expressions
    [InlineData("WITH x AS (SELECT 1 AS n) (SELECT n FROM x)")]
    [InlineData("WITH x AS (SELECT 1 AS n) VALUES (1)")]
    [InlineData("WITH x AS (SELECT 1 AS n) TABLE x")]
    [InlineData("WITH x AS (SELECT 1 AS n) CALL slow(1)")]
    [InlineData("WITH x AS (SELECT 1 AS n) LOAD DATA INFILE '/x' INTO TABLE t")]
    // Not SQL that a database accepts
    [InlineData(";SELECT 1")]
    [InlineData("--SELECT 1\nINSERT INTO t SELECT 1")]
    [InlineData("WITH x AS (SELECT 1) --SELECT 1\nINSERT INTO t SELECT 1")]
    [InlineData("WITH x AS (SELECT 1)) SELECT 1")]
    public void Statement_Without_A_Clear_Main_Keyword_Is_Unknown(string sql)
    {
        Assert.Null(SqlStatementClassifier.IsKillable(sql, Defaults));
    }

    [Fact]
    public void Only_The_Given_Keywords_Are_Killable()
    {
        Assert.True(SqlStatementClassifier.IsKillable("INSERT INTO t VALUES (1)", ["insert"]));
        Assert.False(SqlStatementClassifier.IsKillable("SELECT 1", ["insert"]));
        Assert.False(SqlStatementClassifier.IsKillable("WITH x AS (SELECT 1) SELECT 1", ["SELECT"]));
        Assert.True(SqlStatementClassifier.IsKillable("WITH x AS (SELECT 1) SELECT 1", ["WITH"]));
        Assert.False(SqlStatementClassifier.IsKillable("WITH x AS (SELECT 1) INSERT INTO t SELECT 1", ["WITH", "INSERT"]));
        Assert.False(SqlStatementClassifier.IsKillable("SELECT 1", []));
    }

    // Wherever a write is cut, it's never taken for a read.
    [Theory]
    [InlineData("INSERT INTO t WITH x AS (SELECT 1 AS n) SELECT n FROM x")]
    [InlineData("/* SELECT */ (WITH `select` AS (SELECT ') SELECT ', 1), select_y AS (SELECT 1) -- SELECT\n DELETE FROM t WHERE 1")]
    public void Cut_Write_Is_Never_Killable(string sql)
    {
        for (var length = 0; length <= sql.Length; length++)
        {
            Assert.NotEqual(true, SqlStatementClassifier.IsKillable(sql[..length], Defaults));
        }
    }

    [Theory]
    [InlineData("a, ")]
    [InlineData("'a', ")]
    [InlineData("/**/")]
    [InlineData("((")]
    [InlineData("'")]
    [InlineData("/*")]
    [InlineData("-- ")]
    [InlineData("a")]
    public void Statement_Of_5_MB_Is_Read_In_Linear_Time(string repeated)
    {
        var sql = "WITH x AS (SELECT " + string.Concat(Enumerable.Repeat(repeated, 5_000_000 / repeated.Length));

        var stopwatch = Stopwatch.StartNew();
        SqlStatementClassifier.IsKillable(sql, Defaults);

        // Normally some 50 ms. Quadratic would be hours.
        Assert.InRange(stopwatch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(2));
    }
}
