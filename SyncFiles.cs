using System.Text.Json.Nodes;
using System.Xml.Linq;
using System.Text.RegularExpressions;

namespace Lift;

internal sealed partial class Sync
{
    private void SaveTitle(JsonNode x,int id,int kind,CancellationToken ct)
    {
        var cat=Pilot.Categories[kind-1];
        var title=x["name"]?.ToString();
        if(string.IsNullOrWhiteSpace(title))throw new InvalidDataException("Empty title");
        var year=x["year"]?.ToString();
        var safe=Regex.Replace(title,@"[^\p{L}\p{N} _-]"," ").Trim();
        if(safe.Length>56)safe=safe[..56].Trim();
        var folder=Get("SELECT folder FROM titles WHERE id=$0",id)??$"{safe} ({Regex.Replace(year??"",@"\D","")}) [Lift-{id}]";
        if(Path.GetFileName(folder)!=folder||!folder.EndsWith($"[Lift-{id}]"))throw new InvalidDataException("Invalid folder");
        var dir=Path.Combine(root,cat.Folder,folder);
        var nfo=Path.Combine(dir,cat.Series?"tvshow.nfo":"movie.nfo");
        var info=x["info"];
        var doc=new XElement(cat.Series?"tvshow":"movie",new XElement("title",title),
            new XElement("originaltitle",x["origin_name"]?.ToString()),new XElement("year",year),
            new XElement("plot",info?["description"]?.ToString()),
            new XElement("uniqueid",new XAttribute("type","lift"),id),
            new XElement("thumb",new XAttribute("aspect","poster"),x["poster"]?.ToString()));
        foreach(var field in new[]{"genre","country","director"})
            if(info?[field] is JsonArray values)
                foreach(var v in values)doc.Add(new XElement(field,v?.ToString()));
        var before=Get("SELECT metadata FROM titles WHERE id=$0",id);
        var previous=before==null?null:XElement.Parse(before);
        // Batch responses can omit fields present in individual title responses.
        if(previous!=null)
        {
            foreach(var field in new[]{"originaltitle","year","plot","thumb","genre","country","director"})
            {
                if(doc.Elements(field).Any(e=>!string.IsNullOrWhiteSpace(e.Value))||!previous.Elements(field).Any(e=>!string.IsNullOrWhiteSpace(e.Value)))continue;
                if(doc.Element(field) is XElement first)first.ReplaceWith(previous.Elements(field));
                else doc.Add(previous.Elements(field));
            }
        }
        var metadata=doc.ToString(SaveOptions.DisableFormatting);
        var episodes=x["episodes"]?.ToJsonString()??"{}";
        var digest=Hash(metadata+"|"+episodes+"|"+config.Port);
        var saved=Get("SELECT digest FROM titles WHERE id=$0",id);
        if(saved==digest && File.Exists(nfo))
        {
            Exec("DELETE FROM pending WHERE id=$0",id);
            return;
        }
        var current=File.Exists(nfo)?XElement.Load(nfo):null;
        if(current!=null && External(current,"lift")!=id.ToString())throw new InvalidDataException("ID conflict");
        bool dirty=current==null;
        current??=doc;
        if(!dirty)
        {
            foreach(var group in doc.Elements().GroupBy(e=>e.Name))
            {
                if(group.Key=="uniqueid"||!group.Any(e=>!string.IsNullOrWhiteSpace(e.Value)))continue;
                var present=current.Elements(group.Key).Select(e=>e.Value).ToArray();
                if(present.SequenceEqual(group.Select(e=>e.Value)))continue;
                // Only replace data that still matches our previous Lift snapshot.
                if(present.Any(v=>!string.IsNullOrWhiteSpace(v)) &&
                    !(previous!=null && present.SequenceEqual(previous.Elements(group.Key).Select(e=>e.Value))))continue;
                current.Elements(group.Key).Remove();
                current.Add(group);
                dirty=true;
            }
        }
        string link=$"http://127.0.0.1:{config.Port}/Lift/{id}/";
        var files=new Dictionary<string,string>();
        if(!cat.Series)files[Path.Combine(dir,"movie.strm")]=link+"0/0/play";
        else if(x["episodes"] is JsonObject seasons && seasons.Count>0)
        {
            foreach(var (number,entries) in seasons)
            {
                if(!int.TryParse(number,out int season)||season<0||entries is not JsonArray list)throw new InvalidDataException();
                foreach(var ep in list)
                {
                    var label=ep!.ToString();
                    if(!Regex.IsMatch(label,@"^[0-9]+(-[0-9]+)?$"))throw new InvalidDataException(label);
                    var name=$"S{season:00}"+string.Join("-",label.Split('-').Select(n=>"E"+int.Parse(n).ToString("00")));
                    files.Add(Path.Combine(dir,$"Season {season:00}",name+".strm"),link+season+"/"+label+"/play");
                }
            }
        }
        else throw new InvalidDataException("Missing seasons");
        if(files.Count==0)throw new InvalidDataException("Empty episodes");
        var changes=files.Where(p=>!File.Exists(p.Key)||File.ReadAllText(p.Key)!=p.Value).ToArray();
        if(dirty||changes.Length>0)
        {
            Directory.CreateDirectory(dir);
            // Persist the notification before touching the filesystem. Replaying writes is safe.
            Exec("INSERT OR IGNORE INTO notify VALUES($0)",dir);
            if(dirty)
            {
                current.Save(nfo+".lift-tmp");
                File.Move(nfo+".lift-tmp",nfo,true);
                writes++;
            }
            foreach(var (path,url) in changes)
            {
                ct.ThrowIfCancellationRequested();
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path+".lift-tmp",url);
                File.Move(path+".lift-tmp",path,true);
                writes++;
            }
            if(config.AutoTmdb)Exec("INSERT OR IGNORE INTO artwork VALUES($0)",id);
            changed++;
        }
        Commit(()=>{
            Exec("INSERT OR REPLACE INTO titles VALUES($0,$1,$2,$3,$4,$5,$6,datetime('now'))",
                id,kind,folder,External(current,"tmdb"),digest,metadata,episodes);
            Exec("DELETE FROM pending WHERE id=$0",id);
        });
    }
}
