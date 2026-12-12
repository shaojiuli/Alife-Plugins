using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading;
using QQSuite.Core;

namespace Local.QQMediaBudget;
public static class ImageCompressor
{
    static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect=false }) { Timeout=TimeSpan.FromSeconds(12) };
    static readonly string CacheDir=Path.GetFullPath(Path.Combine(Path.GetTempPath(),"Alife-QQMediaBudget"));
    static readonly ConcurrentDictionary<string,(DateTime Time,string Cq)> Cache=new();
    static string Field(string raw,string name) {var m=Regex.Match(raw,@"(?:,)(?:"+name+@")=(?<v>[^,\]]*)");return m.Success?m.Groups["v"].Value:"";}
    static bool Allowed(Uri u) => u.Scheme=="https" && !u.IsLoopback && new[]{"qpic.cn","qq.com","qq.com.cn"}.Any(h=>u.Host.Equals(h,StringComparison.OrdinalIgnoreCase)||u.Host.EndsWith("."+h,StringComparison.OrdinalIgnoreCase));
    public static string? Prepare(string raw,MediaConfig config,QqIngressContext context=default,QqIngressPipeline? policies=null)
    {
        try
        {
            if(policies?.ImageManagerActive?.Invoke(context)==false)policies=null;
            string source=WebUtility.HtmlDecode(Field(raw,"url"));
            if(string.IsNullOrEmpty(source))source=WebUtility.HtmlDecode(Field(raw,"file"));
            source=source.Replace("&#44;",",").Replace("&#91;","[").Replace("&#93;","]");
            string? known=policies?.OriginalImage?.Invoke(context,raw,null);
            if(known!=null)return known;
            string key=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source+"|"+config.CompressionEdge+"|"+config.JpegQuality+"|"+config.CompressedMaxKb+"|"+config.SourceMaxMb+"|"+config.SourceMaxMegapixels)));
            if(policies?.OriginalImage==null && Cache.TryGetValue(key,out var cached)&&(DateTime.UtcNow-cached.Time).TotalMinutes<15 && File.Exists(Path.Combine(CacheDir,key+".jpg"))) return cached.Cq;
            long limit=Math.Clamp(config.SourceMaxMb,1,32)*1024L*1024L;
            byte[]? original=policies?.LocalOriginal?.Invoke(context,raw);
            if(original==null)
            {
            if(!Uri.TryCreate(source,UriKind.Absolute,out var uri)||!Allowed(uri)) return null;
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(12));
            using var request=new HttpRequestMessage(HttpMethod.Get,uri);
            using var response=Http.Send(request,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
            if(!response.IsSuccessStatusCode||response.Content.Headers.ContentLength>limit)return null;
            using var stream=response.Content.ReadAsStream(deadline.Token);
            using var buffer=new MemoryStream();byte[] chunk=new byte[65536];
            while(true)
            {
                int count=stream.ReadAsync(chunk.AsMemory(),deadline.Token).AsTask().GetAwaiter().GetResult();
                if(count==0)break;
                if(buffer.Length+count>limit)return null;
                buffer.Write(chunk,0,count);
            }
            original=buffer.ToArray();
            }
            if(original.Length>limit)return null;
            string? decision=policies?.OriginalImage?.Invoke(context,raw,original);
            if(decision!=null)return decision;
            var compressed=CompressBytes(original,config);
            if(compressed==null)return null;
            using var imageStream=new MemoryStream(compressed);using var image=Image.FromStream(imageStream);
            Directory.CreateDirectory(CacheDir);
            string path=Path.Combine(CacheDir,key+".jpg");
            // Write new bytes atomically; never alter the source QQ cache.
            string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try {File.WriteAllBytes(temp,compressed);File.Move(temp,path,true);}finally{if(File.Exists(temp))File.Delete(temp);}
            string cq=$"[CQ:image,path={path},file_size={compressed.Length},width={image.Width},height={image.Height}]";
            policies?.ImagePrepared?.Invoke(context,raw,path,compressed);
            if(Cache.Count>256)Cache.Clear();Cache[key]=(DateTime.UtcNow,cq);
            TrimCache(path);
            return cq;
        }
        catch {return null;}
    }
    public static byte[]? CompressBytes(byte[] bytes,MediaConfig config)
    {
        try
        {
            if(bytes.Length<16||bytes.Length>Math.Clamp(config.SourceMaxMb,1,32)*1024L*1024L)return null;
            using var input=new MemoryStream(bytes);using var image=Image.FromStream(input,false,false);
            if(image.Width<=0||image.Height<=0||(double)image.Width*image.Height>Math.Clamp(config.SourceMaxMegapixels,1,100)*1000000d)return null;
            // Apply EXIF orientation before resizing. Animated images intentionally use first frame.
            try {if(image.PropertyIdList.Contains(0x112)) {int v=image.GetPropertyItem(0x112)!.Value![0];var rotation=v switch {2=>RotateFlipType.RotateNoneFlipX,3=>RotateFlipType.Rotate180FlipNone,4=>RotateFlipType.Rotate180FlipX,5=>RotateFlipType.Rotate90FlipX,6=>RotateFlipType.Rotate90FlipNone,7=>RotateFlipType.Rotate270FlipX,8=>RotateFlipType.Rotate270FlipNone,_=>RotateFlipType.RotateNoneFlipNone};image.RotateFlip(rotation);}}catch{}
            int edge=Math.Clamp(config.CompressionEdge,320,2048);
            long target=Math.Clamp(config.CompressedMaxKb,32,2048)*1024L;
            int quality=Math.Clamp(config.JpegQuality,30,95);
            var codec=ImageCodecInfo.GetImageEncoders().FirstOrDefault(c=>c.FormatID==ImageFormat.Jpeg.Guid);
            if(codec==null)return null;
            for(int pass=0;pass<5;pass++)
            {
                double scale=Math.Min(1d,(double)edge/Math.Max(image.Width,image.Height));
                int w=Math.Max(1,(int)Math.Round(image.Width*scale)),h=Math.Max(1,(int)Math.Round(image.Height*scale));
                using var bitmap=new Bitmap(w,h,PixelFormat.Format24bppRgb);
                using(var graphics=Graphics.FromImage(bitmap))
                {graphics.Clear(Color.White);graphics.CompositingQuality=CompositingQuality.HighQuality;graphics.InterpolationMode=InterpolationMode.HighQualityBicubic;graphics.PixelOffsetMode=PixelOffsetMode.HighQuality;graphics.DrawImage(image,0,0,w,h);}
                foreach(int q in new[]{quality,Math.Max(25,quality-15),Math.Max(20,quality-30)}.Distinct())
                {
                    using var output=new MemoryStream();using var parameters=new EncoderParameters(1);
                    parameters.Param[0]=new EncoderParameter(System.Drawing.Imaging.Encoder.Quality,(long)q);
                    bitmap.Save(output,codec,parameters);
                    if(output.Length<=target)return output.ToArray();
                }
                if(edge<=320)break;edge=Math.Max(320,(int)(edge*.75));
            }
        }
        catch {}
        return null;
    }
    static void TrimCache(string keep)
    {
        try
        {
            var files=new DirectoryInfo(CacheDir).GetFiles("*.jpg").OrderByDescending(f=>f.LastWriteTimeUtc).ToArray();
            long bytes=0;int retained=0;
            foreach(var file in files)
            {
                bytes+=file.Length;retained++;
                if(file.FullName!=keep&&(retained>200||bytes>150L*1024*1024))file.Delete();
            }
        }catch{}
    }
}
