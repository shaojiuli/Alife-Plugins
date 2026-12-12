using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Local.GroupAISurvival;

// Diagnostics only. Never feeds chat history or calls any model.
public sealed class RuntimeJournal
{
    readonly object gate=new();
    readonly Queue<string> recent=new();
    public string DirectoryPath {get;}
    public string? WriteError {get;private set;}
    public static DateTimeOffset ChinaNow=>DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8));
    public string CurrentFile=>Path.Combine(DirectoryPath,ChinaNow.ToString("yyyy-MM-dd")+".log");
    public RuntimeJournal(string directory)
    {
        DirectoryPath=directory;
        try
        {
            Directory.CreateDirectory(directory);
            var latest=Directory.EnumerateFiles(directory,"????-??-??.log").OrderByDescending(p=>p,StringComparer.Ordinal).FirstOrDefault();
            if(latest!=null) foreach(string line in File.ReadLines(latest).TakeLast(200))recent.Enqueue(line);
        }
        catch(Exception ex){WriteError=ex.Message;}
    }
    public void Add(string message)
    {
        string line=ChinaNow.ToString("yyyy-MM-dd HH:mm:ss.fff zzz")+" | "+message.Replace('\r',' ').Replace('\n',' ');
        lock(gate)
        {
            recent.Enqueue(line);while(recent.Count>500)recent.Dequeue();
            try {Directory.CreateDirectory(DirectoryPath);File.AppendAllText(CurrentFile,line+Environment.NewLine,new UTF8Encoding(false));WriteError=null;}
            catch(Exception ex){WriteError=ex.Message;}
        }
    }
    public string[] ReadRecent(){lock(gate)return recent.Reverse().ToArray();}
}
public sealed record GroupOverview(long Id,string Name,string State,string Queue,string Waiting,string ActiveRemaining,string OtherAI);
public sealed record RuntimeOverview(bool Enabled,bool Connected,bool Busy,string Time,GroupOverview[] Groups,string[] Lines,string Folder,string File,string? Error);
