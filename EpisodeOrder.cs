using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Lift;

internal static class EpisodeOrder
{
    internal static (int Season,string Label)? Following(JsonArray seasons,int current,string episode)
    {
        if(!int.TryParse(episode.Split('-')[^1],out int last))return null;
        (int Season,string Label)? next=null;
        int first=int.MaxValue;
        foreach(var s in seasons)
        {
            if(!int.TryParse(s?["season"]?.ToString(),out int n)||n<current||s?["episodes"] is not JsonArray episodes)continue;
            foreach(var e in episodes)
            {
                var label=e?["episode_label"]?.ToString();
                if(string.IsNullOrEmpty(label))label=e?["episode"]?.ToString();
                if(label==null||!Regex.IsMatch(label,@"^[0-9]{1,6}(-[0-9]{1,6})?$"))continue;
                var number=int.Parse(label.Split('-')[0]);
                if(n==current&&number<=last)continue;
                if(next==null||n<next.Value.Season||n==next.Value.Season&&number<first)
                {
                    next=(n,label);
                    first=number;
                }
            }
        }
        return next;
    }
}
