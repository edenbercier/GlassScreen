using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using GlassScreenMac.Models;
using Microsoft.Data.Sqlite;

namespace GlassScreenMac.Services;

internal sealed class BrowserHistoryStore : IDisposable
{
    internal const int PageSize = 100;

    private readonly string _databasePath;
    private readonly object _gate = new();
    private Task _pending = Task.CompletedTask;
    private bool _disposed;
    private bool _schemaInitialized;

    public BrowserHistoryStore(string? databasePath = null)
    {
        _databasePath = databasePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library", "Application Support", "GlassScreen", "History", "visits.db");
    }

    public Task<long> RecordAsync(string url, string title, DateTimeOffset visitedAt) =>
        Enqueue(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO Visits (Url, Title, VisitedAtUtc) VALUES ($url, $title, $time)
                RETURNING Id;
                """;
            command.Parameters.AddWithValue("$url", url);
            command.Parameters.AddWithValue("$title", title);
            command.Parameters.AddWithValue("$time", visitedAt.ToUnixTimeMilliseconds());
            return (long)command.ExecuteScalar()!;
        });

    public Task UpdateTitleAsync(long id, string title) =>
        Enqueue(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE Visits SET Title = $title WHERE Id = $id;";
            command.Parameters.AddWithValue("$title", title);
            command.Parameters.AddWithValue("$id", id);
            return command.ExecuteNonQuery();
        });

    public Task<IReadOnlyList<BrowserVisit>> SearchAsync(string search, BrowserVisit? before) =>
        Enqueue<IReadOnlyList<BrowserVisit>>(connection =>
        {
            using var command = connection.CreateCommand();
            connection.CreateFunction<string, string, bool>("contains_text",
                (value, searchTerm) => value.Contains(searchTerm, StringComparison.OrdinalIgnoreCase),
                isDeterministic: true);
            command.CommandText = """
                SELECT Id, Title, Url, VisitedAtUtc FROM Visits
                WHERE ($beforeId IS NULL OR (VisitedAtUtc, Id) < ($beforeTime, $beforeId))
                  AND ($search = '' OR contains_text(Title, $search) OR contains_text(Url, $search))
                ORDER BY VisitedAtUtc DESC, Id DESC
                LIMIT $limit;
                """;
            command.Parameters.AddWithValue("$search", search);
            command.Parameters.AddWithValue("$beforeId", (object?)before?.Id ?? DBNull.Value);
            command.Parameters.AddWithValue("$beforeTime",
                (object?)before?.VisitedAt.ToUnixTimeMilliseconds() ?? DBNull.Value);
            command.Parameters.AddWithValue("$limit", PageSize + 1);

            using var reader = command.ExecuteReader();
            var visits = new List<BrowserVisit>();
            while (reader.Read())
            {
                visits.Add(new BrowserVisit(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3))));
            }
            return visits;
        });

    public Task DeleteAsync(IReadOnlyCollection<long> ids) =>
        Enqueue(connection =>
        {
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM Visits WHERE Id = $id;";
            var parameter = command.Parameters.Add("$id", SqliteType.Integer);
            foreach (long id in ids)
            {
                parameter.Value = id;
                command.ExecuteNonQuery();
            }

            transaction.Commit();
            return true;
        });

    public Task ClearAsync() =>
        Enqueue(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM Visits;";
            return command.ExecuteNonQuery();
        });

    public void Dispose()
    {
        Task pending;
        lock (_gate)
        {
            _disposed = true;
            pending = _pending;
        }

        // The worker never waits for the UI thread.
        try { pending.GetAwaiter().GetResult(); }
        catch (Exception) { /* The operation's caller handles the failure. */ }
    }

    private Task<T> Enqueue<T>(Func<SqliteConnection, T> operation)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var next = _pending.ContinueWith(_ =>
            {
                using var connection = OpenConnection();
                return operation(connection);
            }, TaskScheduler.Default);
            _pending = next;
            return next;
        }
    }

    private SqliteConnection OpenConnection()
    {
        string directory = Path.GetDirectoryName(_databasePath)!;
        if (OperatingSystem.IsMacOS())
        {
            Directory.CreateDirectory(directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        else
        {
            Directory.CreateDirectory(directory);
        }

        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Pooling = false,
            DefaultTimeout = 2
        }.ToString());

        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA secure_delete = ON;";
            command.ExecuteNonQuery();

            if (!_schemaInitialized)
            {
                command.CommandText = """
                    CREATE TABLE IF NOT EXISTS Visits (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Url TEXT NOT NULL,
                        Title TEXT NOT NULL,
                        VisitedAtUtc INTEGER NOT NULL
                    );
                    CREATE INDEX IF NOT EXISTS VisitsByTime ON Visits (VisitedAtUtc DESC, Id DESC);
                    """;
                command.ExecuteNonQuery();
                _schemaInitialized = true;
            }
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
