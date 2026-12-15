namespace Lift;

internal static class SelectionTests
{
    internal static void Run()
    {
        var request=new DownloadRequest(400,-1,"*","h264",720,1,"Fox","local");
        var stems=Enumerable.Range(1,104).Select(i=>$"S01E{i:00}").Reverse()
            .Concat(["S00E01","S02E01-E02","S01E01","invalid"]).ToArray();
        var all=DownloadSelection.Expand(request,stems);
        if(all.Length!=106||all[0].Season!=0||all[100].Episode!="100"||all[^1].Episode!="1-2")
            throw new Exception("series selection");
        if(DownloadSelection.Expand(request with{Season=1},stems).Length!=104||
           DownloadSelection.Expand(request with{Season=2,Episode="1-2"},stems).Length!=1||
           DownloadSelection.Expand(request with{Episode="1"},stems).Length!=0)
            throw new Exception("season selection");
        if(DownloadSelection.VoiceIndex(["Fox","Other"],1,"Fox")!=0||
           DownloadSelection.VoiceIndex(["Other","Fox","Fox"],0,"Fox")!=-1)
            throw new Exception("voice selection");
        string[] states=["Готово","Отменено","Ожидает","Загрузка","Ошибка сети","Ошибка сети · HTTP 502"];
        if(!states.Where(DownloadSelection.Clearable).SequenceEqual(states.Take(2)))throw new Exception("history filter");
        Console.WriteLine("PASS series, season, combined episodes, voice reorder, history filter");
    }
}
