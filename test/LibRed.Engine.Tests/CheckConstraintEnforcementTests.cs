using LibRed;
using LibRed.Engine;
using Xunit;

namespace LibRed.Engine.Tests;

// LibRed enforces CHECK constraints on INSERT and UPDATE: a row is rejected only when a check evaluates to
// explicitly FALSE (NULL/unknown passes). Checks may reference the row's columns and use subqueries.
public class CheckConstraintEnforcementTests : TempDatabaseTest
{
    private static QueryEngine Fresh()
    {
        string path = TemporaryDatabase.CopyPath(Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), "chk-");
        return new QueryEngine(TemporaryDatabase.OpenTracked(path, readOnly: false));
    }

    [Fact]
    public void Simple_check_is_enforced_on_insert()
    {
        var e = Fresh();
        e.ExecuteNonQuery("CREATE TABLE tblInvoices ( ID LONG PRIMARY KEY, Amount DOUBLE, CONSTRAINT CheckAmount CHECK (Amount > 0) )");
        e.ExecuteNonQuery("INSERT INTO tblInvoices (ID, Amount) VALUES (1, 50)");    // passes
        var ex = Assert.Throws<InvalidOperationException>(() =>
            e.ExecuteNonQuery("INSERT INTO tblInvoices (ID, Amount) VALUES (2, -5)")); // violates
        Assert.Contains("CheckAmount", ex.Message);
    }

    [Fact]
    public void Check_is_enforced_on_update()
    {
        var e = Fresh();
        e.ExecuteNonQuery("CREATE TABLE tblInvoices ( ID LONG PRIMARY KEY, Amount DOUBLE, CONSTRAINT CheckAmount CHECK (Amount > 0) )");
        e.ExecuteNonQuery("INSERT INTO tblInvoices (ID, Amount) VALUES (1, 50)");
        var error = Assert.Throws<InvalidOperationException>(() =>
            e.ExecuteNonQuery("UPDATE tblInvoices SET Amount = -1 WHERE ID = 1"));
        Assert.Contains("CheckAmount", error.Message);
        e.ExecuteNonQuery("UPDATE tblInvoices SET Amount = 75 WHERE ID = 1"); // valid update succeeds
        Assert.Equal(75.0, Convert.ToDouble(e.ExecuteQuery("SELECT Amount FROM tblInvoices WHERE ID = 1").Rows.Single()[0]));
    }

    // A row that breaks two rules is refused by its CHECK before any index, and otherwise by the first index, in the
    // table's index order, that refuses it. ACE 16 (measured, these tables — the constraints added in this order —
    // these rows and statements, each in a session of its own): a CHECK beside a missing parent or a duplicate reports
    // the CHECK (3316); a missing parent beside a duplicate in the unique index that follows the relationship's
    // reports the parent (3201); a duplicate primary key beside a missing parent reports the duplicate (3022).
    [Theory]
    [InlineData("INSERT INTO C2 VALUES (11, 7, 11, 5000, 'a')", "validation rule 'ckW'")]
    [InlineData("INSERT INTO C2 VALUES (11, 7, 1, 5, 'a')", "foreign key 'fkC2'")]
    [InlineData("INSERT INTO C2 VALUES (1, 7, 11, 5, 'a')", "the same primary key")]
    [InlineData("INSERT INTO C2 VALUES (11, 1, 1, 5000, 'a')", "validation rule 'ckW'")]
    [InlineData("UPDATE C2 SET Pid = 7, W = 5000 WHERE Id = 2", "validation rule 'ckW'")]
    [InlineData("UPDATE C2 SET Pid = 7, X = 1 WHERE Id = 2", "foreign key 'fkC2'")]
    [InlineData("UPDATE C2 SET Id = 1, Pid = 7 WHERE Id = 2", "the same primary key")]
    [InlineData("UPDATE C2 SET X = 1, W = 5000 WHERE Id = 2", "validation rule 'ckW'")]
    public void A_row_breaking_two_rules_is_refused_by_its_CHECK_first_and_then_by_the_first_index_in_order(string statement, string rule)
    {
        var e = Fresh();
        e.ExecuteNonQuery("CREATE TABLE P (Id LONG CONSTRAINT pkP PRIMARY KEY)");
        e.ExecuteNonQuery("CREATE TABLE C2 (Id LONG CONSTRAINT pkC2 PRIMARY KEY, Pid LONG, X LONG, W LONG, T TEXT(10))");
        e.ExecuteNonQuery("ALTER TABLE C2 ADD CONSTRAINT fkC2 FOREIGN KEY (Pid) REFERENCES P (Id)");
        e.ExecuteNonQuery("ALTER TABLE C2 ADD CONSTRAINT uqX UNIQUE (X)");
        e.ExecuteNonQuery("ALTER TABLE C2 ADD CONSTRAINT ckW CHECK (W < 1000)");
        e.ExecuteNonQuery("INSERT INTO P VALUES (1)");
        e.ExecuteNonQuery("INSERT INTO P VALUES (2)");
        e.ExecuteNonQuery("INSERT INTO C2 VALUES (1, 1, 1, 5, 'a')");
        e.ExecuteNonQuery("INSERT INTO C2 VALUES (2, 2, 2, 5, 'b')");

        // The rule that refuses, named in LibRed's own wording of the three errors.
        Assert.Contains(rule, Assert.ThrowsAny<InvalidOperationException>(() => e.ExecuteNonQuery(statement)).Message);
        Assert.Equal("1,1,1,5,a ; 2,2,2,5,b", string.Join(" ; ",
            e.ExecuteQuery("SELECT Id, Pid, X, W, T FROM C2 ORDER BY Id").Rows.Select(r => string.Join(",", r))));
    }

    [Fact]
    public void Null_value_passes_the_check()
    {
        var e = Fresh();
        e.ExecuteNonQuery("CREATE TABLE tblInvoices ( ID LONG PRIMARY KEY, Amount DOUBLE, CONSTRAINT CheckAmount CHECK (Amount > 0) )");
        // Amount omitted → NULL; (NULL > 0) is unknown, which passes.
        e.ExecuteNonQuery("INSERT INTO tblInvoices (ID) VALUES (1)");
        Assert.Null(e.ExecuteQuery("SELECT Amount FROM tblInvoices WHERE ID = 1").Rows.Single()[0]);
    }

    [Fact]
    public void Subquery_check_is_enforced()
    {
        var e = Fresh();
        e.ExecuteNonQuery("CREATE TABLE tblCreditLimit ( Lmt DOUBLE )");
        e.ExecuteNonQuery("INSERT INTO tblCreditLimit VALUES (100)");
        e.ExecuteNonQuery("CREATE TABLE tblCustomers ( CustomerID LONG PRIMARY KEY, CustomerLimit DOUBLE, " +
            "CONSTRAINT LimitRule CHECK (CustomerLimit <= (SELECT Lmt FROM tblCreditLimit)) )");

        e.ExecuteNonQuery("INSERT INTO tblCustomers (CustomerID, CustomerLimit) VALUES (1, 80)");   // 80 <= 100 → ok
        var ex = Assert.Throws<InvalidOperationException>(() =>
            e.ExecuteNonQuery("INSERT INTO tblCustomers (CustomerID, CustomerLimit) VALUES (2, 200)")); // 200 <= 100 → false
        Assert.Contains("LimitRule", ex.Message);

        // The docs scenario: updating above the limit fails, at/below succeeds.
        var updateError = Assert.Throws<InvalidOperationException>(() =>
            e.ExecuteNonQuery("UPDATE tblCustomers SET CustomerLimit = 200 WHERE CustomerID = 1"));
        Assert.Contains("LimitRule", updateError.Message);
        e.ExecuteNonQuery("UPDATE tblCustomers SET CustomerLimit = 100 WHERE CustomerID = 1");
    }

    // ACE refuses this CREATE TABLE with "Syntax error in CHECK constraint clause." (measured), so the check never
    // reaches a row.
    [Fact]
    public void Check_with_trailing_unparsed_tokens_is_refused_when_created()
    {
        // ACE refuses this exact statement as a syntax error in the CHECK clause (measured).
        var e = Fresh();
        Assert.Throws<LibRed.Sql.Parsing.SqlParseException>(() =>
            e.ExecuteNonQuery("CREATE TABLE T (ID LONG PRIMARY KEY, Amount DOUBLE, " +
                "CONSTRAINT CheckAmount CHECK (Amount > 0 unexpected))"));
    }
}
