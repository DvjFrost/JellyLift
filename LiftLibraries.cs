using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lift;

public sealed class LiftLibraries(ILibraryManager library,MediaBrowser.Model.IO.IFileSystem fs,
    ILogger<LiftLibraries> log):BackgroundService
{
    private static readonly Dictionary<string,string> Names=new()
    {
        ["Movies"]="Фильмы Lift",["Series"]="Сериалы Lift",["Cartoons"]="Мультфильмы Lift",
        ["CartoonSeries"]="Мультсериалы Lift",["AnimeMovies"]="Аниме фильмы Lift",
        ["AnimeSeries"]="Аниме сериалы Lift",["TVShows"]="Телешоу Lift"
    };
    private static readonly SemaphoreSlim Gate=new(1,1);
    private static bool Same(string a,string b)=>Path.GetRelativePath(a,b)==".";
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(8000,ct);
        try{await Ensure(ct);}
        catch(Exception e)when(!ct.IsCancellationRequested){log.LogWarning("Lift library setup: {Error}",e.GetType().Name);}
    }

    internal async Task Ensure(CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            var config=Plugin.Current.Configuration;
            var folders=library.GetVirtualFolders();
            var reload=false;
            foreach(var cat in Pilot.Categories)
            {
                if(!config.EnabledCategories.Split(',').Contains(cat.Api))continue;
                var path=Path.GetFullPath(Path.Combine(config.Root,"Pilot",cat.Folder));
                var name=Names[cat.Folder];
                var existing=folders.FirstOrDefault(f=>f.Locations.Any(l=>Same(l,path)));
                if(existing!=null){reload|=string.IsNullOrEmpty(existing.ItemId);continue;}
                if(folders.Any(f=>string.Equals(f.Name,name,StringComparison.OrdinalIgnoreCase)))
                {
                    log.LogWarning("Lift library name already used: {Name}",name);
                    continue;
                }
                Directory.CreateDirectory(path);
                var types=cat.Series?new[]{"Series","Season","Episode"}:new[]{"Movie"};
                var options=new LibraryOptions{
                    EnableRealtimeMonitor=false,EnableAutomaticSeriesGrouping=false,
                    EnableChapterImageExtraction=false,EnableTrickplayImageExtraction=false,EnableLUFSScan=false,
                    TypeOptions=types.Select(t=>new TypeOptions{Type=t,MetadataFetchers=[],ImageFetchers=[]}).ToArray(),
                    PathInfos=[new MediaPathInfo{Path=path}]
                };
                await library.AddVirtualFolder(name,cat.Series?CollectionTypeOptions.tvshows:CollectionTypeOptions.movies,options,false);
                reload=true;
                log.LogInformation("Lift created library {Name}",name);
            }
            if(reload)await library.ValidateTopLibraryFolders(ct,false);
        }
        finally{Gate.Release();}
    }

    internal async Task IndexLocal(string root,string output,CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            var location=library.GetVirtualFolders().First(f=>f.Locations.Any(l=>Same(l,root)));
            if(library.FindByPath(root,true)==null)await library.ValidateTopLibraryFolders(ct,false);
            var folder=library.FindByPath(root,true) as Folder;
            if(folder==null && Guid.TryParse(location.ItemId,out var guid))folder=library.GetItemById(guid) as Folder;
            if(folder==null)throw new InvalidOperationException("Local library missing");
            var parent=Path.GetDirectoryName(output)!;
            if(Path.GetFileName(parent).StartsWith("Season ",StringComparison.Ordinal))
            {
                folder=library.FindByPath(parent,true) as Folder
                    ??library.FindByPath(Path.GetDirectoryName(parent)!,true) as Folder??folder;
            }
            var opts=new MetadataRefreshOptions(new DirectoryService(fs)){
                MetadataRefreshMode=MetadataRefreshMode.Default,ImageRefreshMode=MetadataRefreshMode.Default,
                ReplaceAllImages=false,ReplaceAllMetadata=false,EnableRemoteContentProbe=false};
            await folder.ValidateChildren(new Progress<double>(),opts,true,false,ct);
            if(library.FindByPath(output,false)==null)throw new InvalidOperationException("File missing from index");
            log.LogInformation("Lift indexed local file in {Library}",location.Name);
        }
        finally{Gate.Release();}
    }
}
