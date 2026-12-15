using MediaBrowser.Model.Tasks;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Lift;

internal static class PreviewImport
{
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
}
