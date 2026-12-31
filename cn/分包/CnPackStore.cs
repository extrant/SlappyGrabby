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
// 下载：先给各条线路测速，从最快的开始试，断了从断点接着下；整包 SHA-256 对得上才解压，所以走第三方镜像也不会装进被改过的文件。

/// <summary>一个分包。文件名带校验值：内容没变，插件更新后也不用重新下载。</summary>
public sealed record CnPack(string Id, string Name, string About, string File, long Size, string Sha256) {
    /// <summary>解压到的文件夹名。</summary>
    public string Key => Sha256[..12];
}

public enum CnPackState { Missing, Waiting, Probing, Downloading, Installing, Ready, Failed }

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
    public bool Busy => State is CnPackState.Waiting or CnPackState.Probing or CnPackState.Downloading or CnPackState.Installing;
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

    private readonly string folder, address, mirrorList;
    private volatile string[] mirrors;   // 加在 GitHub 地址前面的前缀
    private long listAgain = long.MinValue, measuredAt;
    internal Dictionary<string, double>? Measured;   // 线路（地址去掉文件名）→ 每秒字节数；0：没等到，-1：用不了
    private readonly HttpClient http;
    private readonly SemaphoreSlim oneAtATime = new(1);
    private readonly CancellationTokenSource closing = new();
    private readonly Action<string> log;
    public readonly CnPackEntry[] Entries;
    public readonly CnPackChoices Choices;

    // 测试时调短
    internal TimeSpan Stall = TimeSpan.FromSeconds(20), SlowAfter = TimeSpan.FromSeconds(12), Pause = TimeSpan.FromSeconds(3);
    internal TimeSpan ProbeFor = TimeSpan.FromSeconds(5), ListFor = TimeSpan.FromSeconds(4);
    internal long SlowBelow = 100 * 1024;
    private const int Sample = 512 * 1024;

    /// <summary>mirrors：内置的镜像；mirrorList：在线镜像列表的 GitHub 地址，空 = 不更新。</summary>
    public CnPackStore(string folder, string address, string[] mirrors, string mirrorList, CnPackEntry[] entries, Action<string> log) {
        (this.folder, this.address, this.mirrors, this.mirrorList, Entries, this.log) = (folder, address, mirrors, mirrorList, entries, log);
        http = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(8), AutomaticDecompression = DecompressionMethods.None }) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("GrabbySlappy");
        Directory.CreateDirectory(folder);
        try { Choices = JsonSerializer.Deserialize<CnPackChoices>(File.ReadAllText(ChoicesFile)) ?? new(); } catch(Exception) { Choices = new(); }
        try { this.mirrors = ReadMirrors(File.ReadAllBytes(MirrorsFile)) ?? mirrors; } catch(Exception) { }   // 上次取到的列表
        Refresh();
        Tidy();
        foreach(var entry in Entries) if(entry.State == CnPackState.Missing && Choices.Wanted.Contains(entry.Pack.Sha256)) Download(entry);
    }

    private string ChoicesFile => Path.Combine(folder, "choices.json");
    private string MirrorsFile => Path.Combine(folder, "mirrors.json");
    private string PartOf(CnPackEntry entry) => Path.Combine(folder, entry.Pack.File + ".part");

    public void Save() {
        string text;
        lock(Choices) text = JsonSerializer.Serialize(Choices);
        Write(ChoicesFile, text);
    }

    private void Write(string file, string text) {
        try {
            var fresh = $"{file}.{Environment.ProcessId}";
            File.WriteAllText(fresh, text);
            File.Move(fresh, file, true);
        } catch(Exception ex) { log($"{Path.GetFileName(file)} 没有保存：{ex.Message}"); }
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

    public string[] SourceNames => new[] { GitHub }.Concat(mirrors.Select(NameOf)).Append(Custom).ToArray();

    private static string NameOf(string mirror) => "镜像 " + mirror[(mirror.IndexOf("//", StringComparison.Ordinal) + 2)..].TrimEnd('/');

    /// <summary>自定义镜像的前缀；填得不对：null。</summary>
    public static string? PrefixOf(string mirror) =>
        Uri.TryCreate(mirror.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? mirror.Trim().TrimEnd('/') + "/" : null;

    public string UrlOf(CnPack pack) => address + pack.File;

    /// <summary>可用的线路，还没按速度排。选了哪条就只用哪条。</summary>
    internal List<(string Name, string Url)> SourcesFor(CnPack pack) {
        var all = new List<(string Name, string Url)>();
        if(PrefixOf(Choices.Mirror) is { } own) all.Add((Custom, own + UrlOf(pack)));
        all.Add((GitHub, UrlOf(pack)));
        foreach(var mirror in mirrors) all.Add((NameOf(mirror), mirror + UrlOf(pack)));
        var picked = all.Where(s => s.Name == Choices.Source).ToList();
        return picked.Count > 0 ? picked : all;
    }

    /// <summary>道具下载用的线路前缀，空 = 直连。选了哪条就只用哪条。</summary>
    internal string[] Prefixes() {
        var all = new List<(string Name, string Prefix)>();
        if(PrefixOf(Choices.Mirror) is { } own) all.Add((Custom, own));
        all.Add((GitHub, string.Empty));
        foreach(var mirror in mirrors) all.Add((NameOf(mirror), mirror));
        var picked = all.Where(s => s.Name == Choices.Source).ToList();
        return (picked.Count > 0 ? picked : all).Select(s => s.Prefix).ToArray();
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
        if(Choices.Source.Length == 0) await UpdateMirrors(() => entry.State = CnPackState.Probing, token);
        for(var pass = 0; pass < passes; pass++) {
            if(pass > 0) Measured = null;   // 刚才都没下成：重新测
            var sources = await Ranked(entry, SourcesFor(entry.Pack), token);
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

    // ---- 选线路

    /// <summary>镜像列表文件：一组 https 前缀。有一个写错就只跳过那个；一个能用的都没有：null。</summary>
    private static string[]? ReadMirrors(byte[] json) {
        var list = (JsonSerializer.Deserialize<string?[]>(json) ?? Array.Empty<string?>())
            .Where(m => Uri.TryCreate(m, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.IsLoopback) && uri.UserInfo.Length + uri.Query.Length + uri.Fragment.Length == 0)
            .Select(m => new Uri(m!).AbsoluteUri.TrimEnd('/') + "/").Distinct().Take(8).ToArray();
        return list.Length > 0 ? list : null;
    }

    /// <summary>取最新的镜像列表，直连和现有镜像一起问，用最先答对的。取不到就用手上的。取到后一小时、没取到十分钟内不再取。</summary>
    internal async Task UpdateMirrors(Action begin, CancellationToken token) {
        if(mirrorList.Length == 0 || Environment.TickCount64 < listAgain) return;
        begin();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(ListFor);
        var prefixes = mirrors.Prepend(string.Empty);
        if(PrefixOf(Choices.Mirror) is { } own) prefixes = prefixes.Append(own);
        var asks = prefixes.Select(p => Ask(p + mirrorList)).ToList();
        string[]? fresh = null;
        while(fresh == null && asks.Count > 0) {
            var first = await Task.WhenAny(asks);
            asks.Remove(first);
            fresh = await first;
        }
        stop.Cancel();
        await Task.WhenAll(asks);
        token.ThrowIfCancellationRequested();
        listAgain = Environment.TickCount64 + (fresh == null ? 600_000 : 3_600_000);
        if(fresh == null) { log("没有取到最新的镜像列表，先用现有的。"); return; }
        if(fresh.SequenceEqual(mirrors)) return;
        mirrors = fresh;
        Write(MirrorsFile, JsonSerializer.Serialize(fresh));

        async Task<string[]?> Ask(string url) {
            try {
                using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stop.Token);
                if(response.StatusCode != HttpStatusCode.OK) return null;
                await using var body = await response.Content.ReadAsStreamAsync(stop.Token);
                var buffer = new byte[16 * 1024];
                var read = await body.ReadAtLeastAsync(buffer, buffer.Length, false, stop.Token);
                return read < buffer.Length ? ReadMirrors(buffer[..read]) : null;
            } catch(Exception ex) when(ex is HttpRequestException or IOException or JsonException or OperationCanceledException) { return null; }
        }
    }

    /// <summary>按测出来的速度排好。十分钟内用同一次的结果。</summary>
    private async Task<List<(string Name, string Url)>> Ranked(CnPackEntry entry, List<(string Name, string Url)> sources, CancellationToken token) {
        var pack = entry.Pack;
        var part = new FileInfo(PartOf(entry));
        var from = part.Exists && part.Length <= pack.Size ? part.Length : 0;
        if(sources.Count < 2 || pack.Size - from < Sample * 2) return sources;
        string Line(string url) => url[..^pack.File.Length];
        if(Measured is not { } speeds || Environment.TickCount64 - measuredAt > 600_000 || !sources.All(s => speeds.ContainsKey(Line(s.Url)))) {
            entry.State = CnPackState.Probing;
            var found = await Measure(sources.Select(s => s.Url).ToArray(), pack.Size, from, token);
            speeds = new Dictionary<string, double>();
            for(var i = 0; i < found.Length; i++) speeds[Line(sources[i].Url)] = found[i];
            (Measured, measuredAt) = (speeds, Environment.TickCount64);
        }
        var best = speeds.Values.Max();
        // 差不多快就用直连，少占公益镜像；测不通的也留着垫底
        double Score((string Name, string Url) s) => speeds[Line(s.Url)] is var speed && s.Name == GitHub && speed > 0 && speed >= best * .7 ? double.MaxValue : speed;
        return sources.OrderByDescending(Score).ToList();
    }

    /// <summary>同时向各条线路要同一小段，看谁快。有一条到手后，其余的最多再等同样久。</summary>
    private async Task<double[]> Measure(string[] urls, long size, long from, CancellationToken token) {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(ProbeFor);
        var began = System.Diagnostics.Stopwatch.StartNew();
        var finished = 0;
        return await Task.WhenAll(urls.Select(async url => {
            var got = 0;
            try {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Range = new RangeHeaderValue(from, from + Sample - 1);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop.Token);
                if(StartOf(response, size, from) != from) return -1;
                await using var body = await response.Content.ReadAsStreamAsync(stop.Token);
                var buffer = new byte[32 * 1024];
                while(got < Sample) {
                    var read = await body.ReadAsync(buffer, stop.Token);
                    if(read == 0) return -1;
                    got += read;
                }
                if(Interlocked.Exchange(ref finished, 1) == 0) {
                    var (took, left) = (began.Elapsed, ProbeFor - began.Elapsed);
                    var more = took > TimeSpan.FromMilliseconds(500) ? took : TimeSpan.FromMilliseconds(500);
                    stop.CancelAfter(more < left ? more : left > TimeSpan.Zero ? left : TimeSpan.Zero);
                }
            } catch(OperationCanceledException) when(!token.IsCancellationRequested) {   // 没跑完：按到手的算
            } catch(Exception ex) when(ex is HttpRequestException or SourceException or IOException) { return -1; }
            return got / began.Elapsed.TotalSeconds;
        }));
    }

    /// <summary>这个回应从文件的哪里开始。不是我们要的文件就报错。</summary>
    private static long StartOf(HttpResponseMessage response, long size, long have) {
        var range = response.Content.Headers.ContentRange;
        var (start, total) = response.StatusCode switch {
            HttpStatusCode.PartialContent => (range?.From ?? -1, range?.Length),
            HttpStatusCode.OK => (0L, response.Content.Headers.ContentLength),
            HttpStatusCode.NotFound => throw new SourceException("没有这个文件", true),
            var code => throw new SourceException($"服务器返回 {(int)code}"),
        };
        // 有的镜像出错时也回 200，给的却是一张网页
        if(total != size || start != 0 && start != have) throw new SourceException("返回的不是这个分包");
        return start;
    }

    // ---- 下载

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
        var start = StartOf(response, size, have);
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
