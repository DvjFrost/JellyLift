using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;

namespace Lift;

internal sealed class TrackStore : IDisposable
{
    internal static bool Same(string[] audio,string[] subs,string[] newAudio,string[] newSubs)=>
        audio.SequenceEqual(newAudio) && subs.SequenceEqual(newSubs);

    private readonly MemoryCache memory=new(new MemoryCacheOptions{SizeLimit=32*1024*1024});
    private readonly object sync=new();
    public void Dispose()=>memory.Dispose();

    private static SqliteConnection Open(string root)
    {
        var db=new SqliteConnection(new SqliteConnectionStringBuilder{
            DataSource=Path.Combine(root,"track-cache.sqlite"),Pooling=false,DefaultTimeout=1}.ToString());
        try
        {
            db.Open();
            using var cmd=db.CreateCommand();
            cmd.CommandText="""
                CREATE TABLE IF NOT EXISTS tracks(id TEXT PRIMARY KEY, expires INTEGER, data BLOB);
                CREATE INDEX IF NOT EXISTS expires_idx ON tracks(expires);
                """;
            cmd.ExecuteNonQuery();
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    public byte[]? Read(string root,string key)
    {
        if(memory.TryGetValue((root,key),out byte[]? data))return data;
        lock(sync)
        try
        {
            using var db=Open(root);
            using var cmd=db.CreateCommand();
            cmd.CommandText="SELECT expires,data FROM tracks WHERE id=$id AND expires>$now";
            cmd.Parameters.AddWithValue("$id",key);
            cmd.Parameters.AddWithValue("$now",DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            using var row=cmd.ExecuteReader();
            if(!row.Read())return null;
            data=(byte[])row[1];
            return memory.Set((root,key),data,new MemoryCacheEntryOptions().SetSize(data.Length)
                .SetAbsoluteExpiration(DateTimeOffset.FromUnixTimeSeconds(row.GetInt64(0))));
        }
        catch(Exception e) when(e is SqliteException or IOException or UnauthorizedAccessException){return null;}
    }

    public void Save(string root,string key,byte[] data)
    {
        if(data.Length is 0 or > 1048576 || data.AsSpan().IndexOf("://"u8)>=0)return;
        var expiry=DateTimeOffset.UtcNow.AddDays(1);
        lock(sync)
        try
        {
            memory.Set((root,key),data,new MemoryCacheEntryOptions().SetSize(data.Length).SetAbsoluteExpiration(expiry));
            using var db=Open(root);
            using var cmd=db.CreateCommand();
            cmd.CommandText="""
                DELETE FROM tracks WHERE expires<=$now;
                INSERT OR REPLACE INTO tracks VALUES($id,$expiry,$data);
                DELETE FROM tracks WHERE rowid IN (SELECT rowid FROM tracks ORDER BY expires DESC,rowid DESC LIMIT -1 OFFSET 1024);
                """;
            cmd.Parameters.AddWithValue("$now",DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$id",key);
            cmd.Parameters.AddWithValue("$expiry",expiry.ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$data",data);
            cmd.ExecuteNonQuery();
        }
        catch(Exception e) when(e is SqliteException or IOException or UnauthorizedAccessException){ /* RAM only */ }
    }
}
