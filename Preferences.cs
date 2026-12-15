using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Lift;

public sealed class DeviceLimit
{
    public string DeviceId {get;set;}="";
    public int Height {get;set;}
}

internal static class Preferences
{
    internal static int Limit(IEnumerable<DeviceLimit> profiles,string? device,int common)
    {
        int cap=profiles.FirstOrDefault(p=>!string.IsNullOrEmpty(device)&&p.DeviceId==device)?.Height??0;
        return cap is 480 or 720 or 1080 or 2160?cap:common;
    }

    internal static string Key(string value)=>Regex.Replace(Regex.Replace(value.Trim(),@"^\d+[.)]\s+","")
        .ToLowerInvariant().Replace('ё','е'),@"[^\p{L}\p{N}]","");

    internal static int Select(string[] names,string? saved,string priorities)
    {
        var keys=names.Select(Key).ToArray();
        if(!string.IsNullOrWhiteSpace(saved)&&Key(saved) is {Length:>0} key)
        {
            int pos=Array.IndexOf(keys,key);
            if(pos>=0&&Array.LastIndexOf(keys,key)==pos)return pos;
        }
        foreach(var pref in priorities.Split([',',';','\n'],StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries))
        {
            var needle=Key(pref);
            if(needle.Length==0)continue;
            int pos=Array.IndexOf(keys,needle);
            if(pos<0)pos=Array.FindIndex(keys,k=>k.Contains(needle,StringComparison.Ordinal));
            if(pos>=0)return pos;
        }
        return -1;
    }

    internal static string? Voice(string root,Guid user,int series,string? save=null)
    {
        if(user==Guid.Empty||series<=0)return null;
        var path=Path.Combine(root,"voices.sqlite");
        if(save==null&&!File.Exists(path))return null;
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,DefaultTimeout=2,Pooling=false}.ToString());
        db.Open();
        using var cmd=db.CreateCommand();
        if(save!=null)
        {
            cmd.CommandText="CREATE TABLE IF NOT EXISTS voices (user TEXT,series INTEGER,name TEXT NOT NULL,PRIMARY KEY(user,series))";
            cmd.ExecuteNonQuery();
        }
        cmd.Parameters.AddWithValue("$user",user.ToString("N"));
        cmd.Parameters.AddWithValue("$series",series);
        if(save==null)
        {
            cmd.CommandText="SELECT name FROM voices WHERE user=$user AND series=$series";
            return cmd.ExecuteScalar() as string;
        }
        cmd.CommandText="INSERT OR REPLACE INTO voices VALUES($user,$series,$name)";
        cmd.Parameters.AddWithValue("$name",save);
        cmd.ExecuteNonQuery();
        return save;
    }
}
