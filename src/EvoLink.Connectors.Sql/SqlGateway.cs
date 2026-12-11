using System.Data;
using System.Data.Common;
using System.Data.Odbc;
using System.Data.OleDb;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using MySql.Data.MySqlClient;

namespace EvoLink.Connectors.Sql
{
    public enum SqlEngine
    {
        SqlServer,
        MySql,
        Odbc,
        OleDb,
        Sqlite,
    }

    /// <summary>
    /// SQL text specific to an engine: identifier quoting and parameter placeholders.
    /// </summary>
    public sealed class SqlDialect
    {
        public SqlEngine Engine { get; }

        public SqlDialect(SqlEngine engine)
        {
            Engine = engine;
        }

        /// <summary>ODBC and OleDB only accept positional "?" parameters.</summary>
        public bool PositionalParameters => Engine is SqlEngine.Odbc or SqlEngine.OleDb;

        public string Parameter(int index)
            => PositionalParameters ? "?" : $"@p{index}";

        public string ParameterName(int index)
            => PositionalParameters ? $"p{index}" : $"@p{index}";

        /// <summary>
        /// Quotes an identifier ("schema.table" is quoted part by part). A part already delimited ([res.partner], "x" or `x`)
        /// is kept whole, so a table named after an Odoo model can be written "[res.partner]" or "dbo.[res.partner]".
        /// </summary>
        public string Quote(string identifier)
            => string.Join(".", SplitParts(identifier).Select(QuotePart));

        private static List<string> SplitParts(string identifier)
        {
            var parts = new List<string>();
            var part = new System.Text.StringBuilder();
            var i = 0;

            while (i < identifier.Length)
            {
                var c = identifier[i];
                var close = c switch { '[' => ']', '"' => '"', '`' => '`', _ => '\0' };

                if (close != '\0' && part.Length == 0)
                {
                    // Delimited part: read up to the closing delimiter (doubled = escaped).
                    i++;

                    while (i < identifier.Length)
                    {
                        if (identifier[i] == close)
                        {
                            if (i + 1 < identifier.Length && identifier[i + 1] == close)
                            {
                                part.Append(close);
                                i += 2;
                                continue;
                            }

                            i++;
                            break;
                        }

                        part.Append(identifier[i++]);
                    }

                    continue;
                }

                if (c == '.')
                {
                    parts.Add(part.ToString());
                    part.Clear();
                }
                else
                {
                    part.Append(c);
                }

                i++;
            }

            parts.Add(part.ToString());
            return parts;
        }

        private string QuotePart(string part)
            => Engine switch
            {
                SqlEngine.SqlServer or SqlEngine.OleDb => $"[{part.Replace("]", "]]")}]",
                SqlEngine.MySql => $"`{part.Replace("`", "``")}`",
                _ => $"\"{part.Replace("\"", "\"\"")}\"",
            };
    }

    /// <summary>
    /// Access to a SQL database, abstracted for the tests.
    /// </summary>
    public interface ISqlGateway : IAsyncDisposable
    {
        SqlDialect Dialect { get; }
        Task OpenAsync(CancellationToken cancellationToken);
        Task BeginTransactionAsync(CancellationToken cancellationToken);
        Task CommitAsync(CancellationToken cancellationToken);
        Task<List<Dictionary<string, object?>>> QueryAsync(string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken);

        /// <summary>CLR type of each column of a query, from its schema (no row read).</summary>
        Task<Dictionary<string, Type>> GetColumnTypesAsync(string sql, CancellationToken cancellationToken);

        Task<int> ExecuteAsync(string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken);

        /// <summary>True when the last failure broke the connection (the database is unreachable rather than the record refused).</summary>
        bool IsConnectionBroken { get; }

        /// <summary>
        /// A transaction was begun and the database ended it on its own: SQL Server rolls back the whole transaction on some errors
        /// (full transaction log, deadlock, ROLLBACK in a trigger, error with XACT_ABORT). Everything written in it is lost.
        /// </summary>
        bool IsTransactionAborted { get; }

        /// <summary>Error of the command that made the database roll the transaction back, when it went through this gateway.</summary>
        Exception? TransactionAbortCause { get; }
    }

    /// <summary>
    /// ADO.NET implementation. A connection is not thread-safe: the commands are serialised.
    /// </summary>
    public sealed class DbSqlGateway : ISqlGateway
    {
        private readonly DbProviderFactory _factory;
        private readonly string _connectionString;
        private readonly int _commandTimeout;
        private readonly SemaphoreSlim _lock = new(1, 1);
        private DbConnection? _connection;
        private DbTransaction? _transaction;

        public SqlDialect Dialect { get; }

        public bool IsConnectionBroken => _connection is not { State: ConnectionState.Open };

        // A transaction completed behind our back (rolled back by the server) no longer has a connection ("zombie" for SqlClient).
        // MySql.Data keeps it: a deadlock (1213) rolls the whole transaction back, which is noted when the error goes by.
        public bool IsTransactionAborted => _transaction != null && (_aborted || _transaction.Connection == null);

        private bool _aborted;

        public Exception? TransactionAbortCause { get; private set; }

        /// <summary>
        /// Errors after which MySQL (InnoDB) has rolled back the whole transaction, not only the statement:
        /// 1213 = deadlock, 1180/1181 = commit / rollback failure.
        /// </summary>
        private static bool RollsBackTheTransaction(DbException ex)
            => ex is MySqlException { Number: 1213 or 1180 or 1181 };

        public DbSqlGateway(SqlEngine engine, string connectionString, int commandTimeoutSeconds)
        {
            Dialect = new SqlDialect(engine);
            _connectionString = connectionString;
            _commandTimeout = commandTimeoutSeconds;
            _factory = engine switch
            {
                SqlEngine.SqlServer => SqlClientFactory.Instance,
                SqlEngine.MySql => MySqlClientFactory.Instance,
                SqlEngine.Odbc => OdbcFactory.Instance,
                SqlEngine.OleDb => OperatingSystem.IsWindows() ? OleDbFactory.Instance : throw new PlatformNotSupportedException("OleDB n'est disponible que sous Windows."),
                _ => SqliteFactory.Instance,
            };
        }

        public async Task OpenAsync(CancellationToken cancellationToken)
        {
            if (_connection != null)
                return;

            var connection = _factory.CreateConnection() ?? throw new InvalidOperationException("Le fournisseur SQL n'a pas créé de connexion.");
            connection.ConnectionString = _connectionString;
            await connection.OpenAsync(cancellationToken);
            _connection = connection;
        }

        public async Task BeginTransactionAsync(CancellationToken cancellationToken)
        {
            await OpenAsync(cancellationToken);
            _transaction ??= await _connection!.BeginTransactionAsync(cancellationToken);
        }

        public async Task CommitAsync(CancellationToken cancellationToken)
        {
            if (_transaction == null)
                return;

            await _transaction.CommitAsync(cancellationToken);
            await _transaction.DisposeAsync();
            _transaction = null;
            _aborted = false;
            TransactionAbortCause = null;
        }

        public Task<List<Dictionary<string, object?>>> QueryAsync(string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken)
            => RunAsync(async command =>
            {
                var rows = new List<Dictionary<string, object?>>();

                // SqlClient reads a row asynchronously by re-reading each value from its start at every network packet: a value
                // of several MB (html_field_history of a knowledge.article: 285 MB) took hours. With SequentialAccess, ReadAsync
                // stops at the start of the row and every value is read once, in the order of the columns.
                var behavior = _factory is SqlClientFactory ? CommandBehavior.SequentialAccess : CommandBehavior.Default;
                await using var reader = await command.ExecuteReaderAsync(behavior, cancellationToken);

                while (await reader.ReadAsync(cancellationToken))
                {
                    var row = new Dictionary<string, object?>(reader.FieldCount, StringComparer.OrdinalIgnoreCase);
                    for (var i = 0; i < reader.FieldCount; i++)
                        row[reader.GetName(i)] = await reader.IsDBNullAsync(i, cancellationToken) ? null : reader.GetValue(i);

                    rows.Add(row);
                }

                return rows;
            }, sql, parameters, cancellationToken);

        public Task<Dictionary<string, Type>> GetColumnTypesAsync(string sql, CancellationToken cancellationToken)
            => RunAsync(async command =>
            {
                await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SchemaOnly, cancellationToken);
                var types = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);

                for (var i = 0; i < reader.FieldCount; i++)
                    types[reader.GetName(i)] = reader.GetFieldType(i);

                return types;
            }, sql, [], cancellationToken);

        public Task<int> ExecuteAsync(string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken)
            => RunAsync(command => command.ExecuteNonQueryAsync(cancellationToken), sql, parameters, cancellationToken);

        private async Task<T> RunAsync<T>(Func<DbCommand, Task<T>> action, string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken)
        {
            await OpenAsync(cancellationToken);
            await _lock.WaitAsync(cancellationToken);

            try
            {
                // Never run on a transaction the database rolled back: SqlClient would silently drop it and the command would be
                // committed on its own (autocommit), e.g. an operation that was waiting for the lock when another one failed.
                if (IsTransactionAborted)
                    throw new InvalidOperationException("La transaction a été annulée par la base : aucune autre commande n'est exécutée.", TransactionAbortCause);

                await using var command = _connection!.CreateCommand();
                command.CommandText = sql;
                command.CommandTimeout = _commandTimeout;
                command.Transaction = _transaction;

                for (var i = 0; i < parameters.Count; i++)
                {
                    var parameter = command.CreateParameter();
                    parameter.ParameterName = Dialect.ParameterName(i);
                    parameter.Value = parameters[i] ?? DBNull.Value;
                    command.Parameters.Add(parameter);
                }

                try
                {
                    return await action(command);
                }
                catch (DbException ex) when (_transaction != null && (RollsBackTheTransaction(ex) || _transaction.Connection == null))
                {
                    // Kept to explain every following failure (the other operations, the commit) by the real cause.
                    _aborted = true;
                    TransactionAbortCause ??= ex;
                    throw;
                }
            }
            finally
            {
                _lock.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_transaction != null)
            {
                try
                {
                    // Already rolled back by the server: nothing left to roll back (RollbackAsync would throw).
                    if (!IsTransactionAborted)
                        await _transaction.RollbackAsync();
                }
                catch (Exception ex) when (ex is DbException or InvalidOperationException)
                {
                    // The transaction may already be rolled back by the server, or the connection lost.
                }

                await _transaction.DisposeAsync();
                _transaction = null;
                _aborted = false;
                TransactionAbortCause = null;
            }

            if (_connection != null)
            {
                await _connection.DisposeAsync();
                _connection = null;
            }

            _lock.Dispose();
        }
    }
}
