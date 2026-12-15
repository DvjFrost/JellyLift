using System.Text.RegularExpressions;

namespace Lift;

internal sealed class SeasonPlan
{
    internal record Entry(string Stem,int Start,int End,long[] Numbers);
    public List<Entry> Entries {get;}=[];
    public List<string> Issues {get;}=[];
    public int? Last {get;private set;}
    public int Offset {get;private set;}
    internal static bool IsAbsolute(IEnumerable<(int Season,int[] Numbers)> input)
    {
        int season=0,last=0;
        foreach(var row in input.Where(x=>x.Season>0).OrderBy(x=>x.Season))
        {
            if(row.Season!=++season||row.Numbers.Length==0)return false;
            foreach(int n in row.Numbers.Where(v=>v>0).Order())
                if(n!=++last)return false;
        }
        return season>=2&&last>0;
    }
    public static SeasonPlan Build(IEnumerable<string> stems,int season,IEnumerable<long> available,int? previous)
    {
        var result=new SeasonPlan();
        var numbers=available.ToHashSet();
        var files=new List<(string Stem,int First,int Last)>();
        var occupied=new HashSet<int>();
        foreach(var stem in stems)
        {
            var m=Regex.Match(stem,@"^S(\d+)E(\d+)(?:-E(\d+))?$");
            if(!m.Success||!int.TryParse(m.Groups[1].Value,out int n)||n!=season||
                !int.TryParse(m.Groups[2].Value,out int first)||
                !int.TryParse(m.Groups[3].Success?m.Groups[3].Value:m.Groups[2].Value,out int last)||
                last<first||last-first>99)
            {result.Issues.Add(stem+" · неверный диапазон");continue;}
            if(first==0&&!numbers.Contains(0)){result.Issues.Add(stem+" · выпуск № 0");continue;}
            for(int j=0;j<=last-first;j++)
                if(!occupied.Add(first+j))
                {
                    result.Issues.Add(stem+" · пересечение номеров");
                    return result;
                }
            files.Add((stem,first,last));
        }
        if(files.Count==0)return result;
        var positive=occupied.Where(i=>i>0).Order().ToArray();
        var expected=numbers.Where(i=>i>0).Order().ToArray();
        bool contiguous=positive.Length>0&&positive[^1]-positive[0]+1==positive.Length;
        bool complete=contiguous&&positive.Length==expected.Length&&expected[0]==1&&expected[^1]==expected.Length;
        if(contiguous&&positive[0]>1&&previous is >0&&positive[0]==previous+1)
        {
            if(!complete)
            {
                result.Issues.Add($"S{season:00} · сквозная нумерация, Lift {positive.Length}, TMDB {expected.Length}");
                return result;
            }
            result.Offset=previous.Value;
        }
        if(complete&&positive[0]==result.Offset+1)result.Last=positive[^1];
        foreach(var f in files)
        {
            var seq=Enumerable.Range(f.First,f.Last-f.First+1).Select(x=>x==0?0L:(long)x-result.Offset).ToArray();
            if(seq.All(numbers.Contains))result.Entries.Add(new(f.Stem,f.First,f.Last,seq));
            else result.Issues.Add(f.Stem+" · нет номера в TMDB");
        }
        return result;
    }
}
