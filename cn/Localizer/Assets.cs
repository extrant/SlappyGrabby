using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

static class Assets {
    const string Dll = "GrabbySlappy.dll", Props = "GrabbySlappy.RpProps.zip";

    /// <summary>zip：官方包；to：源码副本。副本里已有的（仓库自带的 PropUi）不动。</summary>
    public static int Take(string zip, string to) {
        using var pack = ZipFile.OpenRead(zip);
        using var bytes = new MemoryStream();
        using(var s = pack.GetEntry(Dll)!.Open()) s.CopyTo(bytes);
        bytes.Position = 0;
        using var pe = new PEReader(bytes);
        var meta = pe.GetMetadataReader();
        var data = pe.GetSectionData(pe.PEHeaders.CorHeader!.ResourcesDirectory.RelativeVirtualAddress);
        int taken = 0, unknown = 0;
        foreach(var handle in meta.ManifestResources) {
            var resource = meta.GetManifestResource(handle);
            if(!resource.Implementation.IsNil) continue;
            var name = meta.GetString(resource.Name);
            string? path = null;
            foreach(var (start, folder) in new[] { ("GrabbySlappy.Sounds.", "Sounds"), ("GrabbySlappy.Leash.", "LeashFiles"), ("GrabbySlappy.Ui.", "HeartUi") })
                if(name.StartsWith(start)) path = Path.Combine(folder, Path.GetFileName(name[start.Length..]));
            if(path == null) { Console.WriteLine($"不认识的资源：{name}"); unknown++; continue; }
            if(path.StartsWith("HeartUi") && File.Exists(Path.Combine(to, "PropUi", Path.GetFileName(path)))) continue;
            var reader = data.GetReader((int)resource.Offset, data.Length - (int)resource.Offset);
            var file = Path.Combine(to, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, reader.ReadBytes(reader.ReadInt32()));
            taken++;
        }
        Directory.CreateDirectory(Path.Combine(to, "RpProps"));
        pack.GetEntry(Props)!.ExtractToFile(Path.Combine(to, "RpProps", Props), true);
        Console.WriteLine($"从官方包取出 {taken} 个资源和 {Props}");
        return unknown == 0 ? 0 : 1;
    }
}
