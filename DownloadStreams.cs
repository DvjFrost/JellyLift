using System.Text.RegularExpressions;
using System.Xml.Linq;
using System.Text.Json.Nodes;
using System.Xml;

namespace Lift;

internal record LiftTrack(string Name, Uri[] Parts, int Height=0);
internal record LiftStreams(List<LiftTrack> Video,List<LiftTrack> Audio)
{
    internal static Uri Cdn(Uri root,string path)
    {
        var u=new Uri(root,path);
        if(u.Scheme!="https"||!u.IsDefaultPort||u.UserInfo.Length!=0||
            !u.IdnHost.EndsWith(".infronix.ws",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected CDN");
        return u;
    }
    internal static LiftStreams Parse(string data,Uri url,string codec,JsonArray? names)
    {
        var result=new LiftStreams([],[]);
        string Voice(string? name)=>names?.ElementAtOrDefault(result.Audio.Count)?.ToString()??name??"Оригинал";
        if(codec=="h264")
        {
            var lines=data.Replace("\r","").Split('\n');
            for(int i=0;i<lines.Length;i++)
            {
                var line=lines[i];
                if(line.StartsWith("#EXT-X-MEDIA:")&&line.Contains("TYPE=AUDIO"))
                {
                    string Attr(string key)=>Regex.Match(line,key+"=\"([^\"]+)\"").Groups[1].Value;
                    if(Attr("URI")!="")result.Audio.Add(new(Voice(Attr("NAME")),[Cdn(url,Attr("URI"))]));
                }
                if(line.StartsWith("#EXT-X-STREAM-INF:")&&line.Contains("avc1")&&i+1<lines.Length &&
                    int.TryParse(Regex.Match(line,@"RESOLUTION=\d+x(\d+)").Groups[1].Value,out var h))
                    result.Video.Add(new(h+"p",[Cdn(url,lines[++i].Trim())],h));
            }
            if(result.Audio.Count==0)result.Audio.Add(new("Встроенная",[]));
            return result;
        }
        var root=XElement.Parse(data);
        var ns=root.Name.Namespace;
        if((string?)root.Attribute("type")!="static"||root.Descendants(ns+"ContentProtection").Any()||
            root.Elements(ns+"Period").Count()!=1)throw new InvalidDataException();
        foreach(var rep in root.Descendants(ns+"Representation"))
        {
            var set=rep.Parent!;
            var audio=(string?)set.Attribute("contentType")=="audio" ||
                ((string?)rep.Attribute("mimeType"))?.StartsWith("audio/")==true;
            var height=(int?)rep.Attribute("height")??0;
            if(!audio && height<=0)continue;
            var format=(string?)rep.Attribute("codecs")??(string?)set.Attribute("codecs");
            if(!audio && format!=null && !(codec=="av1"?format.StartsWith("av01"):format.StartsWith("vp09")||format.StartsWith("vp9")))continue;
            var template=rep.Element(ns+"SegmentTemplate")??set.Element(ns+"SegmentTemplate");
            if(template==null)continue;
            var baseUri=url;
            foreach(var level in rep.AncestorsAndSelf().Reverse())
                if(level.Element(ns+"BaseURL") is XElement b)baseUri=Cdn(baseUri,b.Value.Trim());
            int number=(int?)template.Attribute("startNumber")??1;
            Uri Part(string key,long time)
            {
                var path=template.Attribute(key)?.Value??throw new InvalidDataException();
                path=path.Replace("$RepresentationID$",(string?)rep.Attribute("id"))
                    .Replace("$Number$",number.ToString()).Replace("$Time$",time.ToString())
                    .Replace("$Bandwidth$",(string?)rep.Attribute("bandwidth"));
                return Cdn(baseUri,path);
            }
            var parts=new List<Uri>{Part("initialization",0)};
            long time=0;
            void Add(int count,long duration)
            {
                if(count<1||count>50000-parts.Count||duration<=0)throw new InvalidDataException();
                for(int i=0;i<count;i++){parts.Add(Part("media",time));number++;time+=duration;}
            }
            if(template.Element(ns+"SegmentTimeline") is XElement timeline)
                foreach(var entry in timeline.Elements(ns+"S"))
                {
                    time=(long?)entry.Attribute("t")??time;
                    Add(1+((int?)entry.Attribute("r")??0),(long?)entry.Attribute("d")??0);
                }
            else
            {
                var duration=(long?)template.Attribute("duration")??0;
                var seconds=XmlConvert.ToTimeSpan(root.Attribute("mediaPresentationDuration")!.Value).TotalSeconds;
                Add((int)Math.Ceiling(seconds*((long?)template.Attribute("timescale")??1)/duration),duration);
            }
            if(parts.Count<2)throw new InvalidDataException();
            if(audio)result.Audio.Add(new(Voice((string?)set.Attribute("lang")),parts.ToArray()));
            else result.Video.Add(new(height+"p",parts.ToArray(),height));
        }
        return result;
    }

    internal static Uri[] Segments(string data,Uri url)
    {
        if(!data.Contains("#EXT-X-ENDLIST")||data.Contains("#EXT-X-KEY")||data.Contains("#EXT-X-BYTERANGE")||
            data.Contains("#EXT-X-STREAM-INF"))throw new InvalidDataException();
        var parts=new List<Uri>();
        foreach(var line in data.Split('\n',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries))
        {
            if(line.StartsWith("#EXT-X-MAP:"))parts.Add(Cdn(url,Regex.Match(line,"URI=\"([^\"]+)\"").Groups[1].Value));
            else if(!line.StartsWith('#'))parts.Add(Cdn(url,line));
        }
        if(parts.Count is 0 or >50000)throw new InvalidDataException();
        return parts.ToArray();
    }
}
