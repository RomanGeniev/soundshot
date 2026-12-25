using GraphiteCompanion.Services;
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media.Imaging;

namespace GraphiteCompanion.Controls;
internal static class StudioArt
{
    internal sealed record Style(string Title,string Color,bool Light=false,bool Plain=false)
    {
        internal string Path=>Plain?"":"studio:"+Title;
    }
    internal static readonly Style[] Styles={
        new("Лунный хребет","#59E6D7"),new("Северное сияние","#A5F3BE"),
        new("Тёплый вечер","#FFBB83"),new("Первый снег","#365CB6",true),
        new("Винил","#D1AEFF"),new("Графит","#C7D4E5",false,true)
    };
    public static string? Name(string path)=>Styles.FirstOrDefault(x=>!x.Plain&&x.Path==path)?.Title;
    public static Stream Open(string path)
    {
        if(Name(path) is not string title)return File.OpenRead(path);
        var uri=new Uri("pack://application:,,,/Assets/Wallpapers/"+Uri.EscapeDataString(title)+".png");
        return Application.GetResourceStream(uri)?.Stream??throw new FileNotFoundException(title);
    }
    // A user-selected file is decoded before changing preferences. Keep a portable
    // local image even when a removable drive or the original is no longer present.
    public static string Import(string path)
    {
        var bitmap=PictureLoader.Load(path,3840);
        var folder=System.IO.Path.Combine(SettingsStore.Folder,"Wallpapers");
        Directory.CreateDirectory(folder);
        var tmp=System.IO.Path.Combine(folder,Guid.NewGuid().ToString("N")+".tmp");
        try{
            using(var file=File.Create(tmp)){
                var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));encoder.Save(file);
            }
            string hash;using(var file=File.OpenRead(tmp))hash=Convert.ToHexString(SHA256.HashData(file));
            var final=System.IO.Path.Combine(folder,hash+".png");
            File.Move(tmp,final,true);return final;
        }finally{if(File.Exists(tmp))File.Delete(tmp);}
    }
}
