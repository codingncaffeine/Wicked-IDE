using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;

namespace Wicked.Core.ProjectIndex;

/// <summary>One indexed piece and its vector (of length one).</summary>
public sealed record IndexedPiece(string Path, int StartLine, int EndLine, string Hash, float[] Vector);

/// <summary>What was known of a file when it was indexed.</summary>
public readonly record struct FileStamp(long Modified, long Size);

/// <summary>
/// One project's index in a SQLite file: the files as they were, and each piece's lines and vector. It holds none of the
/// code itself. Built with another model or another way of cutting files, it is emptied. Calls block: use a worker.
/// </summary>
public sealed class ProjectIndexStore
{
    private readonly string _connectionString;

    public ProjectIndexStore(string path, string model)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString();
        using var connection = Open();
        Execute(connection, "PRAGMA journal_mode = WAL");
        using var transaction = connection.BeginTransaction();
        Execute(connection, "CREATE TABLE IF NOT EXISTS about (model TEXT NOT NULL, version INTEGER NOT NULL)");
        Execute(connection, "CREATE TABLE IF NOT EXISTS files (path TEXT PRIMARY KEY, modified INTEGER NOT NULL, size INTEGER NOT NULL)");
        Execute(connection, "CREATE TABLE IF NOT EXISTS pieces (path TEXT NOT NULL REFERENCES files(path) ON DELETE CASCADE, start INTEGER NOT NULL, end INTEGER NOT NULL, hash TEXT NOT NULL, vector BLOB NOT NULL, PRIMARY KEY (path, start))");
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT COUNT(*) FROM about WHERE model = $model AND version = $version";
        read.Parameters.AddWithValue("$model", model);
        read.Parameters.AddWithValue("$version", CodePieces.Version);
        if ((long)read.ExecuteScalar()! == 0)
        {
            Execute(connection, "DELETE FROM pieces");
            Execute(connection, "DELETE FROM files");
            Execute(connection, "DELETE FROM about");
            using var write = connection.CreateCommand();
            write.CommandText = "INSERT INTO about (model, version) VALUES ($model, $version)";
            write.Parameters.AddWithValue("$model", model);
            write.Parameters.AddWithValue("$version", CodePieces.Version);
            write.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    public Dictionary<string, FileStamp> Files()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT path, modified, size FROM files";
        using var reader = command.ExecuteReader();
        var files = new Dictionary<string, FileStamp>(StringComparer.Ordinal);
        while (reader.Read()) files[reader.GetString(0)] = new FileStamp(reader.GetInt64(1), reader.GetInt64(2));
        return files;
    }

    public List<IndexedPiece> Pieces()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT path, start, end, hash, vector FROM pieces ORDER BY path, start";
        using var reader = command.ExecuteReader();
        var pieces = new List<IndexedPiece>();
        while (reader.Read())
        {
            pieces.Add(new IndexedPiece(reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetString(3),
                MemoryMarshal.Cast<byte, float>((byte[])reader.GetValue(4)).ToArray()));
        }

        return pieces;
    }

    /// <summary>Puts a file's pieces in place of the ones it had, in one transaction.</summary>
    public void Put(string path, FileStamp stamp, IReadOnlyList<IndexedPiece> pieces)
    {
        ArgumentNullException.ThrowIfNull(pieces);
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        Delete(connection, path);
        using (var file = connection.CreateCommand())
        {
            file.CommandText = "INSERT INTO files (path, modified, size) VALUES ($path, $modified, $size)";
            file.Parameters.AddWithValue("$path", path);
            file.Parameters.AddWithValue("$modified", stamp.Modified);
            file.Parameters.AddWithValue("$size", stamp.Size);
            file.ExecuteNonQuery();
        }

        foreach (var piece in pieces)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO pieces (path, start, end, hash, vector) VALUES ($path, $start, $end, $hash, $vector)";
            command.Parameters.AddWithValue("$path", path);
            command.Parameters.AddWithValue("$start", piece.StartLine);
            command.Parameters.AddWithValue("$end", piece.EndLine);
            command.Parameters.AddWithValue("$hash", piece.Hash);
            command.Parameters.AddWithValue("$vector", MemoryMarshal.AsBytes(piece.Vector.AsSpan()).ToArray());
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    public void Remove(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        foreach (var path in paths) Delete(connection, path);
        transaction.Commit();
    }

    private static void Delete(SqliteConnection connection, string path)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM files WHERE path = $path";
        command.Parameters.AddWithValue("$path", path);
        command.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        Execute(connection, "PRAGMA foreign_keys = ON");
        return connection;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
