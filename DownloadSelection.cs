using System.Text.RegularExpressions;

namespace Lift;

public record DownloadRequest(int Id,int Season,string Episode,string Codec,int Height,int Audio,string Voice,string Destination);

internal static class DownloadSelection
{
    internal static bool Clearable(string state)=>state is "Готово" or "Отменено";

    // Season -1 means all seasons. Season 0 remains available for specials.
    internal static DownloadRequest[] Expand(DownloadRequest request,IEnumerable<string> stems)
    {
        if(request.Season is < -1 or >9999 || request.Season==-1&&request.Episode!="*")return [];
        var items=new List<DownloadRequest>();
        foreach(var stem in stems)
        {
            var match=Regex.Match(stem,@"^S([0-9]{1,4})E([0-9]{1,6})(?:-E([0-9]{1,6}))?$");
            if(!match.Success)continue;
            int season=int.Parse(match.Groups[1].Value);
            string episode=int.Parse(match.Groups[2].Value).ToString();
            if(match.Groups[3].Success)episode+="-"+int.Parse(match.Groups[3].Value);
            if(request.Season!=-1&&request.Season!=season)continue;
            if(request.Episode!="*"&&request.Episode!=episode)continue;
            items.Add(request with{Season=season,Episode=episode});
        }
        return items.Distinct().OrderBy(x=>x.Season).ThenBy(x=>int.Parse(x.Episode.Split('-')[0])).ToArray();
    }

    internal static int VoiceIndex(string[] names,int index,string name)
    {
        if(index>=0&&index<names.Length&&names[index]==name)return index;
        var found=Array.IndexOf(names,name);
        return found==Array.LastIndexOf(names,name)?found:-1;
    }
}
