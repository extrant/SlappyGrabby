using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace GrabbySlappy;

// 分包：不随插件本体安装、装好后再下载的资源。这个文件不依赖 Dalamud，可以单独测试。
// 下载：依次试各条线路，断了从断点接着下；整包 SHA-256 对得上才解压，所以走第三方镜像也不会装进被改过的文件。

/// <summary>一个分包。文件名带校验值：内容没变，插件更新后也不用重新下载。</summary>
public sealed record CnPack(string Id, string Name, string About, string File, long Size, string Sha256) {
    /// <summary>解压到的文件夹名（与上游道具包的规则相同，装过完整版的可以直接沿用）。</summary>
    public string Key => Sha256[..12];
}

public enum CnPackState { Missing, Waiting, Downloading, Installing, Ready, Failed }

public sealed class CnPackEntry(CnPack pack, string root) {
    public readonly CnPack Pack = pack;
    public readonly string Root = root;
    public string Folder => Path.Combine(Root, Pack.Key);
    public bool Unpacked => File.Exists(Path.Combine(Folder, CnPackStore.Marker));
    public volatile CnPackState State;
    public volatile string Problem = string.Empty, From = string.Empty;
    internal long got, speed;
    public long Got => Interlocked.Read(ref got);
    /// <summary>每秒字节数。</summary>
    public long Speed => Interlocked.Read(ref speed);
    public bool Busy => State is CnPackState.Waiting or CnPackState.Downloading or CnPackState.Installing;
    internal CancellationTokenSource? Stop;
}

public sealed class CnPackChoices {
    public List<string> Later { get; set; } = new();     // 选过“以后再说”的分包（校验值）：不再自动弹窗
    public List<string> Wanted { get; set; } = new();    // 点过下载还没装好的：下次启动接着下
    public string Source { get; set; } = string.Empty;   // 线路名；空 = 自动
    public string Mirror { get; set; } = string.Empty;   // 自定义镜像，加在 GitHub 地址前面
}

public sealed class CnPackStore : IDisposable {
    public const string Marker = "unpacked", GitHub = "GitHub 直连", Custom = "自定义镜像";

    private sealed class DiskException(string message, Exception inner) : Exception(message, inner);
    private sealed class SourceException(string message, bool gone = false) : Exception(message) { public readonly bool Gone = gone; }

    private readonly string folder, address;
    private readonly (string Name, string Prefix)[] mirrors;
    private readonly HttpClient http;
    private readonly SemaphoreSlim oneAtATime = new(1);
    private readonly CancellationTokenSource closing = new();
    private readonly Action<string> log;
    public readonly CnPackEntry[] Entries;
    public readonly CnPackChoices Choices;

    // 测试时调短
    internal TimeSpan Stall = TimeSpan.FromSeconds(20), SlowAfter = TimeSpan.FromSeconds(12), Pause = TimeSpan.FromSeconds(3);
    internal long SlowBelow = 100 * 1024;

    public CnPackStore(string folder, string address, (string Name, string Prefix)[] mirrors, CnPackEntry[] entries, Action<string> log) {
        (this.folder, this.address, this.mirrors, Entries, this.log) = (folder, address, mirrors, entries, log);
        http = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(8), AutomaticDecompression = DecompressionMethods.None }) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("GrabbySlappy");
        Directory.CreateDirectory(folder);
        try { Choices = JsonSerializer.Deserialize<CnPackChoices>(File.ReadAllText(ChoicesFile)) ?? new(); } catch(Exception) { Choices = new(); }
        Refresh();
        Tidy();
        foreach(var entry in Entries) if(entry.State == CnPackState.Missing && Choices.Wanted.Contains(entry.Pack.Sha256)) Download(entry);
    }

    private string ChoicesFile => Path.Combine(folder, "choices.json");
    private string PartOf(CnPackEntry entry) => Path.Combine(folder, entry.Pack.File + ".part");

    public void Save() {
        try {
            var fresh = $"{ChoicesFile}.{Environment.ProcessId}";
            lock(Choices) File.WriteAllText(fresh, JsonSerializer.Serialize(Choices));
            File.Move(fresh, ChoicesFile, true);
        } catch(Exception ex) { log($"选择没有保存：{ex.Message}"); }
    }

    /// <summary>看看磁盘上有没有（另一个游戏客户端可能刚装好）。</summary>
    public void Refresh() {
        foreach(var entry in Entries) {
            if(entry.Busy || entry.State == CnPackState.Ready) continue;
            if(entry.Unpacked) entry.State = CnPackState.Ready;
            else try { var part = new FileInfo(PartOf(entry)); Interlocked.Exchange(ref entry.got, part.Exists ? part.Length : 0); } catch(IOException) { }
        }
    }

    /// <summary>旧版本没下完的残片、解压到一半的、已经换成新版的旧分包。只动自己建的。</summary>
    private void Tidy() {
        foreach(var part in Directory.GetFiles(folder, "GrabbySlappy.*.zip.part"))
            if(Entries.All(e => PartOf(e) != part) || Entries.Any(e => PartOf(e) == part && e.State == CnPackState.Ready)) try { File.Delete(part); } catch(Exception) { }
        foreach(var entry in Entries) {
            if(!Directory.Exists(entry.Root)) continue;
            foreach(var old in Directory.GetDirectories(entry.Root)) {
                var name = Path.GetFileName(old);
                var key = name.Length >= 12 && name[..12].All(Uri.IsHexDigit);
                var half = key && name[12..].StartsWith(".new", StringComparison.Ordinal) && Directory.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddDays(-1);
                var replaced = key && name.Length == 12 && name != entry.Pack.Key && entry.State == CnPackState.Ready && File.Exists(Path.Combine(old, Marker));
                if(half || replaced) try { Directory.Delete(old, true); } catch(Exception) { }
            }
        }
    }

    public string[] SourceNames => new[] { GitHub }.Concat(mirrors.Select(m => m.Name)).Append(Custom).ToArray();

    /// <summary>自定义镜像的前缀；填得不对：null。</summary>
    public static string? PrefixOf(string mirror) =>
        Uri.TryCreate(mirror.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? mirror.Trim().TrimEnd('/') + "/" : null;

    public string UrlOf(CnPack pack) => address + pack.File;

    /// <summary>要试的线路，按顺序。选了哪条就只用哪条。</summary>
    internal List<(string Name, string Url)> SourcesFor(CnPack pack) {
        var all = new List<(string Name, string Url)>();
        if(PrefixOf(Choices.Mirror) is { } own) all.Add((Custom, own + UrlOf(pack)));
        all.Add((GitHub, UrlOf(pack)));
        foreach(var (name, prefix) in mirrors) all.Add((name, prefix + UrlOf(pack)));
        var picked = all.Where(s => s.Name == Choices.Source).ToList();
        return picked.Count > 0 ? picked : all;
    }

    public void Download(CnPackEntry entry) {
        if(entry.Busy || entry.State == CnPackState.Ready) return;
        lock(Choices) if(!Choices.Wanted.Contains(entry.Pack.Sha256)) Choices.Wanted.Add(entry.Pack.Sha256);
        Save();
        Run(entry, token => Fetch(entry, token));
    }

    /// <summary>停下，已下载的留着。</summary>
    public void Halt(CnPackEntry entry) {
        lock(Choices) Choices.Wanted.Remove(entry.Pack.Sha256);
        Save();
        try { entry.Stop?.Cancel(); } catch(ObjectDisposedException) { }
    }

    /// <summary>用浏览器下载好的文件。哪个分包按内容认，文件名改过也行。</summary>
    public Task<string> Import(string path) => Task.Run(() => {
        try {
            var size = new FileInfo(path).Length;
            if(!Entries.Any(e => e.Pack.Size == size)) return "这个文件不是当前版本需要的分包，或者没有下载完整。";
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var hash = Convert.ToHexString(SHA256.HashData(file));
            if(Entries.FirstOrDefault(e => e.Pack.Sha256.Equals(hash, StringComparison.OrdinalIgnoreCase)) is not { } entry) return "文件校验不通过，请重新下载。";
            if(entry.State == CnPackState.Ready) return $"{entry.Pack.Name}已经装好了。";
            if(entry.Busy) return $"{entry.Pack.Name}正在下载，请先暂停再导入。";
            file.Position = 0;
            var stream = file;
            var done = Run(entry, _ => { Install(entry, stream); return Task.CompletedTask; });
            done.GetAwaiter().GetResult();
            return entry.State == CnPackState.Ready ? $"{entry.Pack.Name}已装好。" : entry.Problem;
        } catch(Exception ex) { return $"导入失败：{ex.Message}"; }
    });

    private Task Run(CnPackEntry entry, Func<CancellationToken, Task> work) {
        var stop = entry.Stop = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
        entry.Problem = string.Empty;
        entry.State = CnPackState.Waiting;
        return Task.Run(async () => {
            var mine = false;
            try {
                await oneAtATime.WaitAsync(stop.Token);
                mine = true;
                if(!entry.Unpacked) await work(stop.Token);
                lock(Choices) Choices.Wanted.Remove(entry.Pack.Sha256);
                Save();
                entry.State = CnPackState.Ready;
            } catch(OperationCanceledException) when(stop.IsCancellationRequested) {
                entry.State = CnPackState.Missing;
            } catch(Exception ex) {
                entry.Problem = ex.Message;
                entry.State = CnPackState.Failed;
                log($"{entry.Pack.Name}：{ex}");
            } finally {
                Interlocked.Exchange(ref entry.speed, 0);
                if(mine) oneAtATime.Release();
                stop.Dispose();
            }
        });
    }

    private async Task Fetch(CnPackEntry entry, CancellationToken token) {
        var said = new Dictionary<string, string>();
        const int passes = 3;
        for(var pass = 0; pass < passes; pass++) {
            var sources = SourcesFor(entry.Pack);
            var gone = 0;
            for(var i = 0; i < sources.Count; i++) {
                var (name, url) = sources[i];
                entry.From = name;
                entry.State = CnPackState.Downloading;
                try {
                    // 第一轮太慢就换下一条，看看有没有更快的；之后只要在动就等
                    await FetchFrom(entry, url, pass == 0 && i < sources.Count - 1, token);
                    entry.State = CnPackState.Installing;
                    await using(var part = new FileStream(PartOf(entry), FileMode.Open, FileAccess.Read, FileShare.Read)) {
                        if(!Convert.ToHexString(await SHA256.HashDataAsync(part, token)).Equals(entry.Pack.Sha256, StringComparison.OrdinalIgnoreCase)) {
                            part.Close();
                            File.Delete(PartOf(entry));
                            Interlocked.Exchange(ref entry.got, 0);
                            throw new SourceException("文件校验不通过");
                        }
                        part.Position = 0;
                        Install(entry, part);
                    }
                    try { File.Delete(PartOf(entry)); } catch(IOException) { }
                    return;
                } catch(DiskException) { throw; }
                catch(Exception ex) when(!token.IsCancellationRequested && ex is (HttpRequestException or SourceException or IOException or OperationCanceledException)) {
                    said[name] = ex switch {
                        OperationCanceledException => "没有响应",
                        HttpRequestException { StatusCode: null } => "连接不上",
                        IOException => "连接中断",
                        _ => ex.Message,
                    };
                    if(ex is SourceException { Gone: true }) gone++;
                    log($"{entry.Pack.Name}（{name}）：{ex.Message}");
                }
            }
            // 哪条线路都说没有这个文件：再试也一样
            if(gone == sources.Count) throw new SourceException("服务器上还没有这个文件，请过一会儿再试。");
            if(pass < passes - 1) await Task.Delay(Pause, token);
        }
        throw new SourceException(string.Join("\n", said.Select(s => $"{s.Key}：{s.Value}")));
    }

    private async Task FetchFrom(CnPackEntry entry, string url, bool impatient, CancellationToken token) {
        var (part, size) = (PartOf(entry), entry.Pack.Size);
        var have = File.Exists(part) ? new FileInfo(part).Length : 0;
        if(have > size) { File.Delete(part); have = 0; }
        if(have == size) return;
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
        stall.CancelAfter(Stall);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if(have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token);
        var range = response.Content.Headers.ContentRange;
        var (start, total) = response.StatusCode switch {
            HttpStatusCode.PartialContent => (range?.From ?? -1, range?.Length),
            HttpStatusCode.OK => (0L, response.Content.Headers.ContentLength),
            HttpStatusCode.NotFound => throw new SourceException("没有这个文件", true),
            var code => throw new SourceException($"服务器返回 {(int)code}"),
        };
        // 有的镜像出错时也回 200，给的却是一张网页
        if(total != size || start != 0 && start != have) throw new SourceException("返回的不是这个分包");
        if(start < have && impatient) throw new SourceException("不支持断点续传");
        FileStream file;
        try {
            file = new FileStream(part, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
            file.SetLength(start);
            file.Position = start;
        } catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { throw new DiskException("写不进文件，可能另一个游戏客户端正在下载。", ex); }
        await using(file) {
            await using var body = await response.Content.ReadAsStreamAsync(stall.Token);
            var buffer = new byte[128 * 1024];
            var began = System.Diagnostics.Stopwatch.StartNew();
            var (at, markAt, mark) = (start, 0L, start);
            Interlocked.Exchange(ref entry.got, at);
            while(at < size) {
                stall.CancelAfter(Stall);
                var read = await body.ReadAsync(buffer, stall.Token);
                if(read == 0) throw new SourceException("连接中断");
                if(at + read > size) throw new SourceException("返回的不是这个分包");
                try { file.Write(buffer, 0, read); } catch(IOException ex) { throw new DiskException($"写不进文件，请检查磁盘空间。（{ex.Message}）", ex); }
                at += read;
                Interlocked.Exchange(ref entry.got, at);
                var now = began.ElapsedMilliseconds;
                if(now - markAt >= 1000) {
                    Interlocked.Exchange(ref entry.speed, (at - mark) * 1000 / (now - markAt));
                    (markAt, mark) = (now, at);
                }
                if(impatient && began.Elapsed > SlowAfter && (at - start) / began.Elapsed.TotalSeconds < SlowBelow) throw new SourceException("速度太慢");
            }
            try { file.Flush(true); } catch(IOException ex) { throw new DiskException($"写不进文件，请检查磁盘空间。（{ex.Message}）", ex); }
        }
    }

    /// <summary>解压到旁边再整个挪过去：中途断电、退出，不会留下装了一半却当成装好的。</summary>
    private static void Install(CnPackEntry entry, Stream packed) {
        entry.State = CnPackState.Installing;
        var fresh = $"{entry.Folder}.new{Environment.ProcessId}";
        try {
            if(Directory.Exists(fresh)) Directory.Delete(fresh, true);
            Directory.CreateDirectory(fresh);
            using(var zip = new ZipArchive(packed, ZipArchiveMode.Read, true)) zip.ExtractToDirectory(fresh);
            File.WriteAllText(Path.Combine(fresh, Marker), string.Empty);
            if(entry.Unpacked) { Directory.Delete(fresh, true); return; }
            if(Directory.Exists(entry.Folder)) Directory.Delete(entry.Folder, true);
            Directory.Move(fresh, entry.Folder);
        } catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
            try { if(Directory.Exists(fresh)) Directory.Delete(fresh, true); } catch(Exception) { }
            throw new DiskException($"解压失败，请检查磁盘空间。（{ex.Message}）", ex);
        }
    }

    public void Dispose() {
        closing.Cancel();
        http.Dispose();
    }
}
