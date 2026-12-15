using System.Text.RegularExpressions;

namespace Lift;
internal static class TitleMatch
{
    internal static string Norm(string? s)=>Regex.Replace((s??"").ToLowerInvariant().Replace('ё','е'),@"[^\p{L}\p{N}]","");
    internal static string[] Names(string? value)=>Regex.Split(value??"", @"\s+[/|]\s+")
        .Select(s=>s.Trim()).Where(s=>Norm(s).Length>0).DistinctBy(Norm).Take(4).ToArray();

    internal static int Score(string[] local,string[] originals,string? title,string? original)
    {
        bool a=local.Any(s=>Norm(s)==Norm(title));
        bool b=originals.Any(s=>Norm(s)==Norm(original));
        if(a&&b)return 3;
        if(b)return 2;
        if(a||local.Any(s=>Norm(s)==Norm(original))||originals.Any(s=>Norm(s)==Norm(title)))return 1;
        return 0;
    }

}
