using MediaBrowser.Model.Tasks;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Lift;

public sealed class PreviewImport:IScheduledTask
{
    public string Name=>"Lift · Оценить полный импорт";
    public string Key=>"LiftPreview";
    public string Category=>"Lift";
    public string Description=>"Проверить размеры выбранных категорий и свободное место без добавления произведений.";
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()=>[];
    internal static readonly int[] Reference=[68809,2804,16563,807,1573,476,1287];

    internal static async Task<int> Count(int kind,CancellationToken ct)
    {
        var cat=Pilot.Categories[kind-1];
        async Task<int> Read(int page)
        {
            var rows=(await Pilot.Read($"list/categories?category={cat.Api}&page={page}&limit=100&sort=updated",null,ct)).AsArray();
            if(rows.Count>100||rows.Any(x=>x?["type"]?.GetValue<int>()!=kind||!(x["id"]?.GetValue<int>()>0)))
                throw new InvalidDataException(cat.Api);
            return rows.Count;
        }
        int lo=0,hi=3001,mid=(Reference[kind-1]+99)/100;
        while(lo+1<hi)
        {
            int size=await Read(mid);
            if(size==100)lo=mid;
            else if(size==0)hi=mid;
            else if(await Read(mid+1)==0)return (mid-1)*100+size;
            else throw new InvalidDataException("Short page before end: "+cat.Api);
            mid=(hi+lo)/2;
        }
        if(lo==0||lo>=3000)throw new InvalidDataException(cat.Api);
        return lo*100;
    }

    internal static long? Available(string path)
    {
        try
        {
            var full=Path.GetFullPath(path)+Path.DirectorySeparatorChar;
            var drive=DriveInfo.GetDrives().Where(d=>full.StartsWith(d.RootDirectory.FullName,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal))
                .OrderByDescending(d=>d.RootDirectory.FullName.Length).FirstOrDefault();
            return drive?.AvailableFreeSpace;
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException){return null;}
    }

    internal record Estimate(int[] Counts,int[] Existing,long Files,long Bytes,long? Free,long? EstimateBytes,DateTimeOffset Checked);
    public async Task ExecuteAsync(IProgress<double> progress,CancellationToken ct)
    {
        var cfg=Plugin.Current.Configuration;
        string root=Path.GetFullPath(Path.Combine(cfg.Root,"Pilot"));
        Directory.CreateDirectory(root);
        var kinds=Enumerable.Range(1,7).Where(k=>cfg.EnabledCategories.Split(',').Contains(Pilot.Categories[k-1].Api)).ToArray();
        if(kinds.Length==0)throw new InvalidOperationException("Выберите категории Lift");
        var counts=new int[7];var exists=new int[7];
        var dbPath=Path.Combine(root,"lift.sqlite");
        if(File.Exists(dbPath))
        {
            using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=dbPath,Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ToString());
            db.Open();
            using var cmd=db.CreateCommand();
            cmd.CommandText="SELECT kind,count(*) FROM titles GROUP BY kind";
            using var rows=cmd.ExecuteReader();
            while(rows.Read())exists[rows.GetInt32(0)-1]=rows.GetInt32(1);
        }
        long bytes=0,files=0;
        long? estimate=0;
        int done=0;
        foreach(var kind in kinds)
        {
            ct.ThrowIfCancellationRequested();
            int i=kind-1;
            counts[i]=await Count(kind,ct);
            var dir=new DirectoryInfo(Path.Combine(root,Pilot.Categories[i].Folder));
            long category=0;
            if(dir.Exists)
                foreach(var file in dir.EnumerateFiles("*",new EnumerationOptions{RecurseSubdirectories=true,AttributesToSkip=FileAttributes.ReparsePoint}))
                {
                    ct.ThrowIfCancellationRequested();
                    try{var n=file.Length;category+=((n+4095)/4096)*4096;bytes+=n;files++;}
                    catch(FileNotFoundException){}
                }
            if(exists[i]==0||category==0)estimate=null;
            else estimate+=category*Math.Max(0,counts[i]-exists[i])/exists[i];
            progress.Report(100.0*++done/kinds.Length);
        }
        var report=new Estimate(counts,exists,files,bytes,Available(root),estimate,DateTimeOffset.UtcNow);
        string path=Path.Combine(root,"preview.json");
        await File.WriteAllTextAsync(path+".tmp",JsonSerializer.Serialize(report),ct);
        File.Move(path+".tmp",path,true);
    }
}
