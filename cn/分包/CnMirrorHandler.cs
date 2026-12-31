using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace GrabbySlappy;

/// <summary>套在上游的道具下载器外面：先测速，从最快的线路取；这条不通就换下一条。内容由上游按 SHA-256 校验，镜像给错了也不会用。
/// 这个文件不依赖 Dalamud，可以单独测试。</summary>
internal sealed class CnMirrorHandler(HttpMessageHandler inner, Func<CancellationToken, Task<string[]>>? prefixes = null) : DelegatingHandler(inner) {
    private const int Sample = 128 * 1024;
    internal TimeSpan ProbeFor = TimeSpan.FromSeconds(5), AnswerIn = TimeSpan.FromSeconds(10);
    internal long KeepFor = 30 * 60_000;                 // 毫秒：测速结果用多久
    private readonly SemaphoreSlim one = new(1);
    private readonly Dictionary<string, long> lately = new();   // 地址 → 上次要它是什么时候
    private volatile string[] order = Array.Empty<string>();
    private long measuredAt = long.MinValue;

    private static async Task<string[]> FromStore(CancellationToken token) {
        if(CnLines.Update is { } update) await update(token).ConfigureAwait(false);
        return CnLines.Prefixes?.Invoke() ?? [string.Empty];
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) {
        if(request.Method != HttpMethod.Get || request.RequestUri is not { Host: "github.com" } uri && !CnLines.Any) return await base.SendAsync(request, token).ConfigureAwait(false);
        var url = request.RequestUri!.AbsoluteUri;
        var again = false;
        lock(lately) {
            // 刚要过又来要：上次多半断在半路，重新测速
            again = lately.TryGetValue(url, out var last) && Environment.TickCount64 - last < 10 * 60_000;
            if(lately.Count > 500) lately.Clear();
            lately[url] = Environment.TickCount64;
        }
        var lines = await Lines(url, again, token).ConfigureAwait(false);
        HttpResponseMessage? kept = null;
        Exception? why = null;
        for(var i = 0; i < lines.Length; i++) {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(AnswerIn);
            try {
                var said = await base.SendAsync(Copy(request, lines[i] + url), limit.Token).ConfigureAwait(false);
                if(Good(said)) { kept?.Dispose(); return said; }
                kept?.Dispose();
                kept = said;
            } catch(Exception ex) when(!token.IsCancellationRequested && ex is (HttpRequestException or OperationCanceledException)) { why = ex; }
        }
        Volatile.Write(ref measuredAt, long.MinValue);
        // 有的镜像出错也回 200，给的却是网页：当作没连上
        if(kept is { IsSuccessStatusCode: true }) { kept.Dispose(); kept = null; }
        return kept ?? throw (why as HttpRequestException ?? new HttpRequestException("哪条线路都连不上", why));
    }

    private static bool Good(HttpResponseMessage said) =>
        said.StatusCode is HttpStatusCode.OK or HttpStatusCode.PartialContent && said.Content.Headers.ContentType?.MediaType is not ("text/html" or "application/json");

    private static HttpRequestMessage Copy(HttpRequestMessage from, string url) {
        var to = new HttpRequestMessage(HttpMethod.Get, url) { Version = from.Version, VersionPolicy = from.VersionPolicy };
        foreach(var (name, values) in from.Headers) to.Headers.TryAddWithoutValidation(name, values);
        return to;
    }

    private async Task<string[]> Lines(string url, bool again, CancellationToken token) {
        await one.WaitAsync(token).ConfigureAwait(false);
        try {
            var age = Volatile.Read(ref measuredAt) is var at && at == long.MinValue ? long.MaxValue : Environment.TickCount64 - at;
            var all = await (prefixes ?? FromStore)(token).ConfigureAwait(false);
            if(all.Length < 2) return all;
            if(age < (again ? 60_000 : KeepFor) && all.All(order.Contains)) return order.Where(all.Contains).ToArray();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            stop.CancelAfter(ProbeFor);
            var speeds = await Task.WhenAll(all.Select(p => Speed(p + url, stop, token))).ConfigureAwait(false);
            var best = speeds.Max();
            order = all.Select((p, i) => (p, Score: p.Length == 0 && speeds[i] > 0 && speeds[i] >= best * .7 ? double.MaxValue : speeds[i])).OrderByDescending(x => x.Score).Select(x => x.p).ToArray();
            Volatile.Write(ref measuredAt, Environment.TickCount64);
            return order;
        } finally { one.Release(); }
    }

    private async Task<double> Speed(string url, CancellationTokenSource stop, CancellationToken token) {
        var began = Stopwatch.StartNew();
        var got = 0;
        try {
            using var ask = new HttpRequestMessage(HttpMethod.Get, url);
            ask.Headers.UserAgent.ParseAdd("GrabbySlappy");
            ask.Headers.Range = new RangeHeaderValue(0, Sample - 1);
            using var said = await base.SendAsync(ask, stop.Token).ConfigureAwait(false);
            if(!Good(said)) return -1;
            await using var body = await said.Content.ReadAsStreamAsync(stop.Token).ConfigureAwait(false);
            var buffer = new byte[32 * 1024];
            while(got < Sample && await body.ReadAsync(buffer, stop.Token).ConfigureAwait(false) is var n and > 0) got += n;
            // 有一条到手后，其余的最多再等同样久
            if(!stop.IsCancellationRequested) stop.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(began.ElapsedMilliseconds, 500, 2500)));
        } catch(OperationCanceledException) when(!token.IsCancellationRequested) { }   // 没跑完：按到手的算
        catch(Exception ex) when(ex is HttpRequestException or IOException) { return -1; }
        return got / Math.Max(began.Elapsed.TotalSeconds, .001);
    }
}

/// <summary>线路从哪来：分包下载器启动后填上，没有它就只用直连。</summary>
internal static class CnLines {
    internal static Func<string[]>? Prefixes;
    internal static Func<CancellationToken, Task>? Update;
    internal static bool Any;   // 测试用：不限于 github.com
}
