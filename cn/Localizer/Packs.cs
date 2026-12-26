using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// 分包：把音效和 RP 道具从插件本体里拿出来，各打成一个包，并写出 CnPackList.cs（文件名、大小、校验值）。
static class Packs {
    record Pack(string Id, string Name, string About);
    record Config(string Address, string MirrorList, Pack[] Packs);

    /// <summary>stage：生成的源码；config：分包.json；mirrors：镜像列表；to：分包放哪。</summary>
    public static int Make(string stage, string config, string mirrors, string to) {
        var c = JsonSerializer.Deserialize<Config>(File.ReadAllText(config), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Directory.CreateDirectory(to);
        foreach(var old in Directory.GetFiles(to, "GrabbySlappy.*.zip")) File.Delete(old);
        static string Quote(string s) => JsonSerializer.Serialize(s, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        var code = new StringBuilder("// 构建时生成（cn/Localizer/Packs.cs）\nnamespace GrabbySlappy;\n\ninternal static class CnPackList {\n");
        code.Append($"    public const string Address = {Quote(c.Address)};\n");
        code.Append($"    public const string MirrorList = {Quote(c.MirrorList)};\n");
        code.Append($"    public static readonly string[] Mirrors = {{ {string.Join(", ", JsonSerializer.Deserialize<string[]>(File.ReadAllText(mirrors))!.Select(Quote))} }};\n");
        foreach(var pack in c.Packs) {
            var bytes = pack.Id switch {
                "Sounds" => Zip(Path.Combine(stage, "Sounds")),
                "RpProps" => File.ReadAllBytes(Path.Combine(stage, "RpProps", "GrabbySlappy.RpProps.zip")),
                _ => throw new InvalidDataException($"不认识的分包：{pack.Id}"),
            };
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var file = $"GrabbySlappy.{pack.Id}.{hash[..12]}.zip";
            File.WriteAllBytes(Path.Combine(to, file), bytes);
            code.Append($"    public static readonly CnPack {pack.Id} = new({Quote(pack.Id)}, {Quote(pack.Name)}, {Quote(pack.About)}, {Quote(file)}, {bytes.LongLength}, {Quote(hash)});\n");
            Console.WriteLine($"{pack.Name}：{file}，{bytes.LongLength / 1e6:0.0} MB");
        }
        File.WriteAllText(Path.Combine(stage, "CnPackList.cs"), code.Append("}\n").ToString());

        // 本体不再带这两样
        var project = Path.Combine(stage, "GrabbySlappy.csproj");
        var text = File.ReadAllText(project);
        foreach(var (line, count) in new[] { (@"^.*<EmbeddedResource Include=""Sounds\\.*\r?\n", 3), (@"^.*<None Include=""RpProps\\.*\r?\n", 1) }) {
            var found = Regex.Matches(text, line, RegexOptions.Multiline).Count;
            if(found != count) throw new InvalidDataException($"csproj 里应有 {count} 行 {line}，找到 {found} 行：上游改了资源的打包方式");
            text = Regex.Replace(text, line, "", RegexOptions.Multiline);
        }
        File.WriteAllText(project, text);
        return 0;
    }

    /// <summary>同样的内容每次打出来都一样：按名字排序，时间固定。</summary>
    static byte[] Zip(string folder) {
        using var bytes = new MemoryStream();
        using(var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
            foreach(var file in Directory.GetFiles(folder).OrderBy(Path.GetFileName, StringComparer.Ordinal)) {
                var entry = zip.CreateEntry(Path.GetFileName(file), CompressionLevel.SmallestSize);
                entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var to = entry.Open();
                to.Write(File.ReadAllBytes(file));
            }
        return bytes.ToArray();
    }
}
