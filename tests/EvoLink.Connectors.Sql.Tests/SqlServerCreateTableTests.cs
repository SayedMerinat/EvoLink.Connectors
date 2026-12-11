using Microsoft.Data.SqlClient;
using Ortolan.Core.Models;
using Ortolan.Core.Pipeline;

namespace EvoLink.Connectors.Sql.Tests
{
    /// <summary>
    /// createTable / addMissingColumns on SQL Server (LocalDB of the development machine), the engine of the OdooToolbox exports:
    /// types of the columns, Unicode, identity. Skipped when LocalDB is not installed.
    /// </summary>
    public sealed class SqlServerCreateTableTests : IDisposable
    {
        private const string Server = @"(localdb)\MSSQLLocalDB";
        private readonly string _database = "ConnectorsTests_" + Guid.NewGuid().ToString("N")[..8];
        private readonly bool _available;

        public SqlServerCreateTableTests()
        {
            try
            {
                Execute("master", $"CREATE DATABASE [{_database}]");
                _available = true;
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException)
            {
                _available = false;
            }
        }

        public void Dispose()
        {
            if (!_available)
                return;

            SqlConnection.ClearAllPools();
            Execute("master", $"ALTER DATABASE [{_database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_database}]");
        }

        private string ConnectionString(string database)
            => new SqlConnectionStringBuilder { DataSource = Server, InitialCatalog = database, IntegratedSecurity = true, TrustServerCertificate = true, ConnectTimeout = 15 }.ToString();

        private object? Execute(string database, string sql)
        {
            using var connection = new SqlConnection(ConnectionString(database));
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return command.ExecuteScalar();
        }

        private List<string> Columns(string table)
        {
            using var connection = new SqlConnection(ConnectionString(_database));
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT c.name + ' ' + UPPER(t.name) + CASE WHEN t.name IN ('nvarchar', 'varchar') THEN '(' + CASE c.max_length WHEN -1 THEN 'MAX' ELSE CAST(c.max_length AS varchar) END + ')' ELSE '' END
                FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id
                WHERE c.object_id = OBJECT_ID('{table}') ORDER BY c.column_id
                """;
            using var reader = command.ExecuteReader();
            var columns = new List<string>();
            while (reader.Read())
                columns.Add(reader.GetString(0));

            return columns;
        }

        private static JobContext Context()
            => new()
            {
                JobId = Guid.NewGuid().ToString("N"),
                ServiceId = "sqlserver-create-tests",
                Mode = SyncMode.Full,
                Sync = new SyncOptions { KeyFields = ["id"], DeleteMissing = true },
            };

        private SqlSynchroniserModule Synchroniser(Action<SqlSynchroniserModule>? configure = null)
        {
            var module = new SqlSynchroniserModule { Engine = SqlEngine.SqlServer, ConnectionString = ConnectionString(_database), Table = "dbo.my_products" };
            configure?.Invoke(module);
            return module;
        }

        [SkippableFact]
        public async Task CreateTable_OnSqlServer_LikeOdootosql()
        {
            Skip.IfNot(_available, "SQL Server LocalDB indisponible sur cette machine.");

            var products = new List<Entity>
            {
                new() { ["id"] = 1L, ["active"] = true, ["name"] = "😀 Привет € ’ é", ["list_price"] = 1234.5678901m, ["qty"] = 0L, ["date_start"] = new DateTime(2024, 3, 1), ["categ_id"] = "[5, 'Mobilier']" },
                new() { ["id"] = 2L, ["active"] = false, ["name"] = "L'été", ["list_price"] = null, ["qty"] = 7L, ["date_start"] = null, ["categ_id"] = null },
            };

            var output = await Synchroniser(s =>
            {
                s.CreateTable = true;
                s.ColumnTypes = new() { ["date_start"] = "DATE", ["list_price"] = "FLOAT(53)" };
            }).ActAsync(products, Context());

            Assert.All(output, e => Assert.Equal(SyncResult.Created, e.SyncResult));
            Assert.Equal(["id BIGINT", "active BIT", "name NVARCHAR(MAX)", "list_price FLOAT", "qty BIGINT", "date_start DATE", "categ_id NVARCHAR(MAX)"], Columns("dbo.my_products"));

            // Unicode kept (parameters), 0 kept, full precision.
            Assert.Equal("😀 Привет € ’ é", Execute(_database, "SELECT name FROM dbo.my_products WHERE id = 1"));
            Assert.Equal(0L, Execute(_database, "SELECT qty FROM dbo.my_products WHERE id = 1"));
            Assert.Equal(1234.5678901d, (double)Execute(_database, "SELECT list_price FROM dbo.my_products WHERE id = 1")!, 9);

            // A field added afterwards becomes a column; the existing rows are kept.
            products[0]["default_code"] = "A001";
            await Synchroniser(s => s.AddMissingColumns = true).ActAsync(products, Context());

            Assert.Equal("default_code NVARCHAR(MAX)", Columns("dbo.my_products").Last());
            Assert.Equal("A001", Execute(_database, "SELECT default_code FROM dbo.my_products WHERE id = 1"));
            Assert.Equal(2, Execute(_database, "SELECT COUNT(*) FROM dbo.my_products"));
        }

        [SkippableFact]
        public async Task OdootosqlColumnTypes_IntRealDate_AreNotRewrittenAtTheNextRun()
        {
            Skip.IfNot(_available, "SQL Server LocalDB indisponible sur cette machine.");

            List<Entity> Products() =>
            [
                new() { ["id"] = 1L, ["list_price"] = 2018.71m, ["sequence"] = 12L, ["start_date"] = new DateTime(2024, 3, 1) },
                new() { ["id"] = 2L, ["list_price"] = 123456.78m, ["sequence"] = null, ["start_date"] = null },
            ];

            void Configure(SqlSynchroniserModule s)
            {
                s.CreateTable = true;
                s.ColumnTypes = new() { ["id"] = "INT", ["list_price"] = "REAL", ["sequence"] = "INT", ["start_date"] = "DATE" };
            }

            await Synchroniser(Configure).ActAsync(Products(), Context());
            Assert.Equal(["id INT", "list_price REAL", "sequence INT", "start_date DATE"], Columns("dbo.my_products"));

            // REAL keeps 7 significant digits: the value read back (2018.7099609375) must compare equal to 2018.71.
            var second = await Synchroniser(Configure).ActAsync(Products(), Context());
            Assert.All(second, e => Assert.Equal(SyncResult.Unchanged, e.SyncResult));

            var changed = Products();
            changed[0]["list_price"] = 2018.72m;
            var third = await Synchroniser(Configure).ActAsync(changed, Context());
            Assert.Equal(SyncResult.Updated, third.Single(e => e.GetString("id") == "1").SyncResult);
            Assert.Equal(2018.72f, (float)Execute(_database, "SELECT list_price FROM dbo.my_products WHERE id = 1")!);
        }

        [SkippableFact]
        public async Task CreateTable_WithIdentity_OnSqlServer()
        {
            Skip.IfNot(_available, "SQL Server LocalDB indisponible sur cette machine.");

            var output = await Synchroniser(s =>
            {
                s.CreateTable = true;
                s.Table = "dbo.Produit";
                s.IdentityColumn = "ID";
                s.KeyFields = ["OdooId"];
            }).ActAsync([new() { ["OdooId"] = 10L, ["Nom"] = "Chaise" }, new() { ["OdooId"] = 11L, ["Nom"] = "Table" }], Context());

            Assert.Equal(["ID BIGINT", "OdooId BIGINT", "Nom NVARCHAR(MAX)"], Columns("dbo.Produit"));
            Assert.Equal(["1", "2"], output.Select(e => e.Metadata[SqlSynchroniserModule.IdMetadataKey]));
        }

        /// <summary>
        /// SQL Server rolls back the whole transaction on some errors (full transaction log "LOG_BACKUP", deadlock...): the module
        /// must not count it as the failure of one record and go on with a dead transaction, whose commit then failed with
        /// "SqlTransaction est terminé". A ROLLBACK in a trigger ends the transaction the same way.
        /// </summary>
        [SkippableTheory]
        [InlineData(1)]
        [InlineData(4)]
        public async Task ATransactionRolledBackByTheServer_FailsTheModuleWithAClearMessage_AndKeepsNothing(int parallelism)
        {
            Skip.IfNot(_available, "SQL Server LocalDB indisponible sur cette machine.");

            Execute(_database, "CREATE TABLE dbo.my_products (id BIGINT PRIMARY KEY, name NVARCHAR(100)); INSERT dbo.my_products VALUES (1, N'Avant'), (2, N'Autre')");
            Execute(_database, """
                CREATE TRIGGER dbo.simulate_full_log ON dbo.my_products AFTER UPDATE AS
                BEGIN
                    IF EXISTS (SELECT 1 FROM inserted WHERE name = N'boom')
                    BEGIN
                        ROLLBACK TRANSACTION;
                        THROW 50000, N'journal plein (simulé)', 1;
                    END
                END
                """);

            var source = new List<Entity>
            {
                new() { ["id"] = 3L, ["name"] = "Nouveau" },
                new() { ["id"] = 1L, ["name"] = "boom" },
                new() { ["id"] = 2L, ["name"] = "Modifié" },
            };

            // Operations waiting for the connection when the transaction is rolled back must not be written on their own (autocommit).
            source.AddRange(Enumerable.Range(10, 30).Select(i => new Entity { ["id"] = (long)i, ["name"] = $"Ligne {i}" }));

            var error = await Assert.ThrowsAsync<Ortolan.Core.Exceptions.TargetUnavailableException>(
                () => Synchroniser(s => { s.UseTransaction = true; s.MaxDegreeOfParallelism = parallelism; }).ActAsync(source, Context()));

            Assert.Contains("a annulé toute la transaction", error.Message);
            Assert.Contains("journal plein (simulé)", error.Message);
            Assert.DoesNotContain("SqlTransaction", error.Message);

            // Nothing kept: neither the row created before the error, nor the updates.
            Assert.Equal(2, Execute(_database, "SELECT COUNT(*) FROM dbo.my_products"));
            Assert.Equal("Avant", Execute(_database, "SELECT name FROM dbo.my_products WHERE id = 1"));
            Assert.Equal("Autre", Execute(_database, "SELECT name FROM dbo.my_products WHERE id = 2"));

            // Without the failing value, the same synchronisation goes through.
            source[1]["name"] = "Après";
            var output = await Synchroniser(s => s.UseTransaction = true).ActAsync(source, Context());
            Assert.DoesNotContain(output, e => e.IsFailed);
            Assert.Equal(source.Count, Execute(_database, "SELECT COUNT(*) FROM dbo.my_products"));
        }

        /// <summary>
        /// A value of several tens of MB (html_field_history of a knowledge.article reaches 285 MB) is read in one pass:
        /// read asynchronously without SequentialAccess, SqlClient re-reads the value from its start at each network packet,
        /// and the reading of the target took hours.
        /// </summary>
        [SkippableFact]
        public async Task QueryAsync_LargeValue_IsReadQuickly()
        {
            Skip.IfNot(_available, "SQL Server LocalDB indisponible sur cette machine.");

            const int length = 20_000_000;
            Execute(_database, $"CREATE TABLE dbo.big (id INT, txt NVARCHAR(MAX), n INT); INSERT dbo.big VALUES (1, REPLICATE(CAST(N'é' AS nvarchar(max)), {length}), 7), (2, NULL, NULL)");

            await using var gateway = new DbSqlGateway(SqlEngine.SqlServer, ConnectionString(_database), 120);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var rows = await gateway.QueryAsync("SELECT id, txt, n FROM dbo.big ORDER BY id", [], CancellationToken.None);
            watch.Stop();

            Assert.Equal(length, ((string)rows[0]["txt"]!).Length);
            Assert.Equal(7, rows[0]["n"]);
            Assert.Null(rows[1]["txt"]);
            Assert.Null(rows[1]["n"]);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"Lecture de {length * 2 / 1_000_000} Mo en {watch.Elapsed.TotalSeconds:N1} s.");
        }
    }
}
