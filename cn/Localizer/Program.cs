using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

// 国服汉化工具。
//   extract <源码> <译文表>          把界面文本更新进译文表：已有译文保留，换了文件的沿用旧译，新文本 zh 为空，上游删掉的移进 旧译.tsv
//   take    <源码> <译文表> <表>      把 待翻译.tsv 里填好的译文收进译文表
//   pending <源码> <译文表> <表>      重写 待翻译.tsv：还没翻的原文，一行一条
//   apply   <源码> <译文表> <输出> [lenient]  写出套好译文的源码；译文有错就报错退出（lenient：有错的那几处保留英文，照常继续）
//   stats   <源码> <译文表>          还有多少没翻
//   skipped <源码>                    没收进译文表的文本（查漏用）
Console.OutputEncoding = Encoding.UTF8;
if(args.Length < 2) { Console.Error.WriteLine("extract|apply|stats|skipped <源码> <译文表> [输出]"); return 2; }
var json = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
var source = Path.GetFullPath(args[1]);
var files = Directory.Exists(source) ? Directory.GetFiles(source, "*.cs").OrderBy(f => f, StringComparer.Ordinal).ToArray() : Array.Empty<string>();
// 少数光换文字解决不了的地方：补丁.json，按原文整段替换；上游改了那一段（找不到或不止一处）就报错
var patchFile = args.Length > 2 ? Path.Combine(Path.GetFullPath(args[2]), "..", "补丁.json") : "";
var patches = File.Exists(patchFile) ? JsonSerializer.Deserialize<List<Patch>>(File.ReadAllText(patchFile), json)! : new();
// 平时当标识跳过的小写单词里，真会显示给玩家的：文件<Tab>成员<Tab>文本
var extraFile = args.Length > 2 ? Path.Combine(Path.GetFullPath(args[2]), "..", "补收.tsv") : "";
if(File.Exists(extraFile)) foreach(var l in File.ReadLines(extraFile).Where(l => l.Contains('\t'))) Rules.Extra.Add(l);
// 同一组的补丁要么全打，要么全不打：上游改了其中一处，整组跳过
string? Patched(string code, Patch p) {
    var eol = code.Contains("\r\n") ? "\r\n" : "\n";
    var find = p.Find.ReplaceLineEndings(eol);
    var at = code.IndexOf(find, StringComparison.Ordinal);
    if(at < 0 || !p.All && code.IndexOf(find, at + 1, StringComparison.Ordinal) >= 0) return null;
    return p.All ? code.Replace(find, p.Replace.ReplaceLineEndings(eol)) : code[..at] + p.Replace.ReplaceLineEndings(eol) + code[(at + find.Length)..];
}
var skippedPatches = new List<Patch>();
foreach(var group in patches.GroupBy(p => p.Group)) {
    var code = new Dictionary<string, string>();
    foreach(var p in group) {
        var path = Path.Combine(source, p.File);
        if(!code.TryGetValue(p.File, out var text)) text = File.Exists(path) ? File.ReadAllText(path) : "";
        if(Patched(text, p) is not { } next) { skippedPatches.Add(p); break; }
        code[p.File] = next;
    }
}
patches.RemoveAll(p => skippedPatches.Any(s => s.Group == p.Group));
SyntaxTree Parse(string f) {
    var code = File.ReadAllText(f);
    foreach(var p in patches.Where(p => p.File == Path.GetFileName(f))) code = Patched(code, p) ?? throw new InvalidDataException($"补丁互相冲突 {p.File}（{p.Why}）：{p.Find}");
    return CSharpSyntaxTree.ParseText(code, new CSharpParseOptions(LanguageVersion.Preview), f);
}

// 上游仓库不带音效、牵绳模型、道具包：从同版本的官方包（latest.zip）里取出来，放回 csproj 要的位置
if(args[0] == "assets") return Assets.Take(args[1], args[2]);
// 音效和 RP 道具单独打包，本体里去掉
if(args[0] == "packs") return Packs.Make(args[1], args[2], args[3], args[4]);

if(args[0] == "skipped") {
    foreach(var f in files) foreach(var u in Units.In(Parse(f).GetRoot()))
        if(Rules.Why(u) is { } why && Regex.IsMatch(u.Text, "[A-Za-z]{2}")) Console.WriteLine($"{why}\t{Path.GetFileName(f)}:{u.Line}\t{u.Member} | {u.Use}\t{u.Text.ReplaceLineEndings("\\n")}");
    return 0;
}

var tables = Path.GetFullPath(args[2]);
string TableOf(string f) => Path.Combine(tables, Path.GetFileNameWithoutExtension(f) + ".json");
List<Entry> Load(string f) => File.Exists(TableOf(f)) ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(TableOf(f)), json)! : new();

switch(args[0]) {
    case "extract": {
        Directory.CreateDirectory(tables);
        int fresh = 0, gone = 0, total = 0, moved = 0;
        // 上游常把代码挪到别的文件：同一句原文在别处只有一种译法，就直接沿用
        var archive = Path.Combine(tables, "..", "旧译.tsv");
        var known = new Dictionary<string, HashSet<string?>>();
        void Know(string en, string? zh) { if(zh == "") return; if(!known.TryGetValue(en, out var all)) known[en] = all = new(); all.Add(zh); }
        var before = Directory.GetFiles(tables, "*.json").OrderBy(x => x, StringComparer.Ordinal).SelectMany(x => JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(x), json)!).ToList();
        foreach(var e in before) Know(e.En, e.Zh);
        // 单个词最容易一词多义：至少两个文件里都是同一种译法才沿用，否则留给人看
        var seen = before.Where(e => e.Zh != "").GroupBy(e => e.En).ToDictionary(g => g.Key, g => g.Count());
        var kept = File.Exists(archive) ? File.ReadLines(archive).Where(l => l.Contains('\t')).Select(l => l.Split('\t')).ToDictionary(p => Line.In(p[0]), p => Line.In(p[1])) : new();
        foreach(var (en, zh) in kept) if(!known.ContainsKey(en)) Know(en, zh);
        foreach(var lost in Directory.GetFiles(tables, "*.json").Where(t => !files.Any(f => TableOf(f) == t))) File.Delete(lost);
        var used = new HashSet<string>();
        foreach(var f in files) {
            var old = Load(f).ToDictionary(e => e.En);
            var now = new Dictionary<string, Entry>();
            foreach(var u in Units.In(Parse(f).GetRoot())) {
                if(Rules.Why(u) != null) continue;
                if(!now.TryGetValue(u.Text, out var e)) {
                    now[u.Text] = e = old.TryGetValue(u.Text, out var was) ? was : new Entry { En = u.Text, Zh = "" };
                    if(e.Zh == "" && known.TryGetValue(u.Text, out var other) && other.Count == 1 && (seen.GetValueOrDefault(u.Text) > 1 || u.Text.Split("##")[0].Trim().Contains(' '))) { e.Zh = other.First(); if(was == null) moved++; }
                    else if(was == null) fresh++;
                    e.Where = new(); e.Holes = u.Holes.Count == 0 ? null : u.Holes.Select(h => Regex.Replace(h.Expr.ToString(), @"\s+", " ") + h.Suffix).ToList();
                }
                var where = $"{u.Member} | {u.Use}";
                if(!e.Where!.Contains(where)) e.Where.Add(where);
            }
            gone += old.Keys.Count(k => !now.ContainsKey(k));
            total += now.Count;
            used.UnionWith(now.Keys);
            if(now.Count == 0) { File.Delete(TableOf(f)); continue; }
            File.WriteAllText(TableOf(f), JsonSerializer.Serialize(now.Values.ToList(), json).ReplaceLineEndings("\n") + "\n");
        }
        foreach(var e in before) if(e.Zh is { Length: > 0 } && !used.Contains(e.En)) kept.TryAdd(e.En, e.Zh);
        File.WriteAllText(archive, string.Concat(kept.Where(k => !used.Contains(k.Key)).OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => $"{Line.Out(k.Key)}\t{Line.Out(k.Value)}\n")));
        Console.WriteLine($"共 {total} 条，新增 {fresh}，沿用旧译 {moved}，移除 {gone}");
        return 0;
    }
    case "stats": {
        int all = 0, done = 0, kept = 0;
        foreach(var f in files) {
            var t = Load(f);
            var left = t.Count(e => e.Zh == "");
            all += t.Count; done += t.Count(e => e.Zh is { Length: > 0 }); kept += t.Count(e => e.Zh == null);
            if(left > 0) Console.WriteLine($"{left,5}  {Path.GetFileName(f)}");
        }
        Console.WriteLine($"共 {all} 条：已译 {done}，保留原文 {kept}，未译 {all - done - kept}");
        return 0;
    }
    // 未译的列成一行一条：编号、原文、占位符、用处。填好译文后用 import 收回来（编号<Tab>译文；译文写 = 表示保留原文）
    case "todo": {
        var wanted = args[3].Split(',');
        foreach(var f in files.Where(f => wanted.Contains(Path.GetFileNameWithoutExtension(f)))) {
            var t = Load(f);
            for(var i = 0; i < t.Count; i++) if(t[i].Zh == "")
                Console.WriteLine($"{Path.GetFileNameWithoutExtension(f)}:{i}\t{Line.Out(t[i].En)}\t{(t[i].Holes == null ? "" : Line.Out(string.Join(" ¦ ", t[i].Holes!)))}\t{Line.Out(string.Join(" ; ", t[i].Where!.Take(3)))}");
        }
        return 0;
    }
    // 通用词（原文<Tab>译文）填进所有文件里还没译的同一文本；带 ## ID 的一并填
    case "fill": {
        var words = File.ReadLines(args[3]).Where(l => l.Contains('\t')).Select(l => l.Split('\t', 2)).ToDictionary(p => Line.In(p[0]), p => Line.In(p[1]));
        var filled = 0;
        foreach(var f in files) {
            var t = Load(f);
            foreach(var e in t.Where(e => e.Zh == "")) {
                var id = Regex.Match(e.En, @"#{2,3}.*$", RegexOptions.Singleline).Value;
                if(!words.TryGetValue(e.En[..^id.Length], out var zh)) continue;
                e.Zh = zh == "=" ? null : zh + id; filled++;
            }
            if(t.Count > 0) File.WriteAllText(TableOf(f), JsonSerializer.Serialize(t, json).ReplaceLineEndings("\n") + "\n");
        }
        Console.WriteLine($"填好 {filled}");
        return 0;
    }
    case "import": {
        int taken = 0, bad = 0;
        foreach(var group in File.ReadLines(args[3]).Where(l => l.Contains('\t')).Select(l => l.Split('\t', 2)).GroupBy(p => p[0].Split(':')[0].TrimStart('\uFEFF'))) {
            var f = files.FirstOrDefault(x => Path.GetFileNameWithoutExtension(x) == group.Key);
            if(f == null) { Console.WriteLine($"没有这个文件：{group.Key}"); bad++; continue; }
            var t = Load(f);
            var units = Units.In(Parse(f).GetRoot()).Where(u => Rules.Why(u) == null).GroupBy(u => u.Text).ToDictionary(g => g.Key, g => g.First());
            foreach(var p in group) {
                if(!int.TryParse(p[0].Split(':')[1], out var i) || i < 0 || i >= t.Count) { Console.WriteLine($"编号不对：{p[0]}"); bad++; continue; }
                var zh = Line.In(p[1]);
                if(zh == "=") { t[i].Zh = null; taken++; continue; }
                var wrong = units.TryGetValue(t[i].En, out var u) ? Check.Of(u, zh).Where(x => x.Bad).Select(x => x.What).ToList() : new() { "源码里没有这条，先 extract" };
                if(zh.Length == 0) wrong.Add("译文是空的");
                if(wrong.Count > 0) { Console.WriteLine($"{p[0]} {string.Join("；", wrong)}\n    原：{Line.Out(t[i].En)}\n    译：{p[1]}"); bad++; continue; }
                t[i].Zh = zh; taken++;
            }
            File.WriteAllText(TableOf(f), JsonSerializer.Serialize(t, json).ReplaceLineEndings("\n") + "\n");
        }
        Console.WriteLine($"收下 {taken}，退回 {bad}");
        return bad == 0 ? 0 : 1;
    }
    case "take": {
        if(!File.Exists(args[3])) return 0;
        int taken = 0, bad = 0;
        var filled = File.ReadLines(args[3]).Select(l => l.TrimStart('\uFEFF').Split('\t')).Where(p => p.Length > 1 && !p[0].StartsWith("# ") && p[1].Trim().Length > 0)
            .GroupBy(p => Line.In(p[0])).ToDictionary(g => g.Key, g => Line.In(g.Last()[1].Trim(' ')));
        if(filled.Count == 0) { Console.WriteLine("没有填好的译文"); return 0; }
        var refused = new HashSet<string>();
        foreach(var f in files) {
            var t = Load(f);
            var todo = t.Where(e => e.Zh == "" && filled.ContainsKey(e.En)).ToList();
            if(todo.Count == 0) continue;
            var units = Units.In(Parse(f).GetRoot()).Where(u => Rules.Why(u) == null).GroupBy(u => u.Text).ToDictionary(g => g.Key, g => g.First());
            foreach(var e in todo) {
                var zh = filled[e.En];
                if(zh == "=") { e.Zh = null; taken++; continue; }
                var id = Regex.Match(e.En, @"#{2,3}.*$", RegexOptions.Singleline).Value;
                if(id.Length > 0 && !zh.Contains("##")) zh += id;   // 控件 ID 忘了抄：补上
                var wrong = units.TryGetValue(e.En, out var u) ? Check.Of(u, zh).Where(x => x.Bad).Select(x => x.What).ToList() : new() { "源码里没有这条，先 extract" };
                if(wrong.Count > 0) { if(refused.Add(e.En)) Console.WriteLine($"退回：{string.Join("；", wrong)}\n    原：{Line.Out(e.En)}\n    译：{Line.Out(zh)}"); bad++; continue; }
                e.Zh = zh; taken++;
            }
            File.WriteAllText(TableOf(f), JsonSerializer.Serialize(t, json).ReplaceLineEndings("\n") + "\n");
        }
        Console.WriteLine($"收下 {taken}，退回 {bad}");
        return 0;
    }
    case "pending": {
        var left = files.SelectMany(f => Load(f).Where(e => e.Zh == "").Select(e => (E: e, File: Path.GetFileNameWithoutExtension(f)))).GroupBy(x => x.E.En).ToList();
        var said = new Dictionary<string, string>();   // 填过但被退回的：留着，好改
        if(File.Exists(args[3])) foreach(var p in File.ReadLines(args[3]).Select(l => l.TrimStart('\uFEFF').Split('\t')).Where(p => p.Length > 1 && !p[0].StartsWith("# ") && p[1].Trim().Length > 0)) said[Line.In(p[0])] = p[1];
        var text = new StringBuilder("# 原文\t译文（填这一列；写 = 表示保留英文）\t出现在\t占位符\n");
        foreach(var g in left) text.Append($"{Line.Out(g.Key)}\t{said.GetValueOrDefault(g.Key, "")}\t{string.Join("、", g.Select(x => $"{x.File}（{x.E.Where![0]}）").Take(3))}\t{string.Join(" ¦ ", (g.First().E.Holes ?? new()).Select((h, i) => $"{{{i}}}={Line.Out(h)}"))}\n");
        File.WriteAllText(args[3], text.ToString());
        Console.WriteLine($"待翻译 {left.Count} 条");
        return 0;
    }
    case "apply": {
        var output = Path.GetFullPath(args[3]);
        var lenient = args.Length > 4 && args[4] == "lenient";
        var report = new List<string>();
        void Tell(string line) { Console.WriteLine(line); report.Add(line); }
        Directory.CreateDirectory(output);
        int errors = 0, warnings = 0, replaced = 0;
        foreach(var p in skippedPatches) {
            if(p.Must || !lenient) errors++;
            Tell($"{(p.Must || !lenient ? "错误" : "跳过")} 补丁“{p.Group}”对不上 {p.File}（{p.Why}）：{Line.Out(p.Find.Trim())}");
        }
        // 代码拿来比较的文字（state == "Connected"）：译了一边，另一边也得跟着换。每一条都要在 比较文本.json 里有交代
        var comparedFile = Path.Combine(tables, "..", "比较文本.json");
        var compared = File.Exists(comparedFile) ? JsonSerializer.Deserialize<List<Compared>>(File.ReadAllText(comparedFile), json)! : new();
        var shownIn = files.SelectMany(f => Load(f).Where(e => e.Zh is { Length: > 0 }).Select(e => (e.En, File: Path.GetFileNameWithoutExtension(f), e.Zh))).ToLookup(x => x.En);
        // 声明过期（显示它的文件改了译文，或已经不显示它）的不算数
        foreach(var c in compared.Where(c => c.Zh != null && c.From!.Count > 0).ToList()) {
            var shown = shownIn[c.En].Where(x => c.From!.Contains(x.File)).ToList();
            if(shown.Count > 0 && shown.All(x => x.Zh == c.Zh)) continue;
            if(shown.Count > 0) { if(!lenient) errors++; Tell($"{(lenient ? "跳过" : "错误")} {string.Join("、", shown.Select(x => x.File))} 里“{c.En}”的译文和 比较文本.json 不一致"); }
            compared.Remove(c);
        }
        var english = new HashSet<string>();   // 拿来比较又没有交代的：整句保留英文，比较才不会失效
        foreach(var f in files) {
            var name = Path.GetFileNameWithoutExtension(f);
            foreach(var u in Units.In(Parse(f).GetRoot()).Where(Rules.Compares)) {
                if(!shownIn.Contains(u.Text) || compared.Any(c => c.En == u.Text && (c.Zh == null || c.Files!.Contains(name)))) continue;
                if(lenient) english.Add(u.Text); else errors++;
                Tell($"{(lenient ? "保留英文" : "错误")} {name}.cs:{u.Line} 拿来比较的文字译过（{string.Join("、", shownIn[u.Text].Select(x => $"{x.File}={x.Zh}").Distinct().Take(6))}），比较文本.json 里没有交代: {u.Text}");
            }
        }
        foreach(var f in files) {
            var tree = Parse(f);
            var root = tree.GetRoot();
            var table = Load(f).Where(e => e.Zh is { Length: > 0 }).ToDictionary(e => e.En);
            var seen = new HashSet<string>();
            var swaps = new Dictionary<SyntaxNode, (Unit U, string Zh)>();
            foreach(var u in Units.In(root)) {
                if(english.Contains(u.Text)) continue;
                if(Rules.Compares(u) && compared.FirstOrDefault(c => c.En == u.Text && c.Zh != null && c.Files!.Contains(Path.GetFileNameWithoutExtension(f))) is { } same) { swaps[u.Node] = (u, same.Zh!); continue; }
                if(Rules.Why(u) != null || !table.TryGetValue(u.Text, out var e)) continue;
                seen.Add(u.Text);
                var zh = e.Zh!;
                if(e.In != null && (e.In.TryGetValue($"{u.Member} | {u.Use}", out var here) || e.In.TryGetValue(u.Member, out here))) { if(here == null) continue; zh = here; }
                // 控件的文字就是它的 ID：译文后面补上原文作 ID，两个控件译成同一个词也不会冲突
                var plain = zh;
                if(u.Label && !zh.Contains("##")) zh += "##" + u.Text;
                var wrong = false;
                foreach(var problem in Check.Of(u, plain)) {
                    if(problem.Bad && lenient) wrong = true; else if(problem.Bad) errors++; else warnings++;
                    Tell($"{(problem.Bad ? lenient ? "保留英文" : "错误" : "警告")} {Path.GetFileName(f)}:{u.Line} {problem.What}: {zh}");
                }
                if(wrong) continue;
                swaps[u.Node] = (u, zh);
            }
            // 从里到外替换：占位符里的表达式自己也可能有译文
            var next = root.ReplaceNodes(swaps.Keys, (was, inner) => {
                var (u, zh) = swaps[was];
                replaced++;
                return Emit.Node(u, inner, zh).WithTriviaFrom(was);
            });
            var path = Path.Combine(output, Path.GetFileName(f));
            var text = next.ToFullString();
            if(!File.Exists(path) || File.ReadAllText(path) != text) File.WriteAllText(path, text, new UTF8Encoding(true));
        }
        var names = files.Select(Path.GetFileName).ToHashSet();
        foreach(var stale in Directory.GetFiles(output, "*.cs")) if(!names.Contains(Path.GetFileName(stale))) File.Delete(stale);
        File.WriteAllLines(Path.Combine(output, "报告.txt"), report);
        File.WriteAllLines(Path.Combine(output, "跳过的补丁.txt"), skippedPatches.Select(p => p.Group).Distinct());
        Console.WriteLine($"替换 {replaced} 处，警告 {warnings}，错误 {errors}");
        return errors == 0 ? 0 : 1;
    }
}
return 2;

/// <summary>译文表里的一条。Zh：译文；空 = 未译；null = 有意保留原文。In：个别成员里用别的译文（null = 那里保留原文）。</summary>
sealed class Entry {
    [JsonPropertyName("en")] public string En { get; set; } = "";
    [JsonPropertyName("zh"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? Zh { get; set; }
    [JsonPropertyName("in")] public Dictionary<string, string?>? In { get; set; }
    [JsonPropertyName("holes")] public List<string>? Holes { get; set; }
    [JsonPropertyName("where")] public List<string>? Where { get; set; }
}

/// <summary>拿来比较的文字。Zh：Files 里的比较改用这个译文，From 里显示用的译文必须与它相同；null = 查过，比较的不是界面文字。</summary>
sealed class Compared {
    [JsonPropertyName("en")] public string En { get; set; } = "";
    [JsonPropertyName("zh"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? Zh { get; set; }
    [JsonPropertyName("files")] public List<string>? Files { get; set; }
    [JsonPropertyName("from")] public List<string>? From { get; set; }
    [JsonPropertyName("why")] public string? Why { get; set; }
}

/// <summary>Group：同组的一起打或一起跳过。All：出现几处都换。Must：打不上就不能发版。</summary>
sealed class Patch {
    [JsonPropertyName("group")] public string Group { get; set; } = "";
    [JsonPropertyName("all")] public bool All { get; set; }
    [JsonPropertyName("must")] public bool Must { get; set; }
    [JsonPropertyName("file")] public string File { get; set; } = "";
    [JsonPropertyName("why")] public string Why { get; set; } = "";
    [JsonPropertyName("find")] public string Find { get; set; } = "";
    [JsonPropertyName("replace")] public string Replace { get; set; } = "";
}

static class Rules {
    public static readonly HashSet<string> Extra = new();
    public static bool Compares(Unit u) => u.Use == "compare" || u.Use == "index" || Regex.IsMatch(u.Use, @"^call:.*\b(StartsWith|EndsWith|Contains|ContainsKey|Equals|IndexOf|TryGetValue)$");

    static readonly Regex Technical = new(@"^\S*[_/\\]\S*$|^[a-z0-9]+(\.[a-z0-9]+)+$|^(GrabbySlappy|Dalamud|Penumbra|Glamourer|Brio|CustomizePlus|Honorific)\.\S*$|\.(png|wav|ogg|json|txt|zip|dll|tex|mdl|mtrl|pap|tmb|scd|avfx)$|^https?://\S+$", RegexOptions.Compiled);
    static readonly Regex Identifier = new(@"^[A-Z][a-z0-9]+([A-Z][A-Za-z0-9]*)+(\[\d+\])?$|^[0-9A-Fa-f]{6,}$|^(\w+=[-0-9.]+,?)+$|^[a-z]+ [0-9.]+(, [a-z]+ [0-9.]+)*$", RegexOptions.Compiled);
    // 普通单词（shown / nobody / nearby …）只有真拿去显示时才收
    static readonly Regex Shows = new(@"^hole$|^call:(ImGui\.(Text|Button|SmallButton|Checkbox|RadioButton|Slider|Drag|Combo|BeginCombo|BeginTabItem|Selectable|MenuItem|TableSetupColumn|CollapsingHeader|TreeNode|SetTooltip|ColorEdit|InputText)|Chat\.Print|.*\bSay$|PluginTip\.|.*(Tip|Label|Heading|Button|Toggle)$)|^set:(say|said|why|label|text|title|tip|note|state|status|name)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    /// <summary>作者专用的窗口和命令：要作者的密钥（IsDev）才打得开，不翻。</summary>
    static readonly HashSet<string> DevFiles = new() { "BodyView", "ClimaxCapture", "DevWindow", "DpsDev", "DpsRecording", "DripTest", "EmoteRecord", "ExpressionCapture", "FaceCapture", "FaceRecord", "FluidTest", "HandDemo", "LeashDev", "PerfRecord", "PerfScene", "PhoneDev", "PoseRecord", "RpPropTest", "SignsDev", "TestCloneDev", "TimelineRec", "TuningWindow" };
    /// <summary>步骤名、状态名：只写进日志。</summary>
    static readonly HashSet<string> LogFiles = new() { "Frame", "FrameSteps", "Frames", "Unload", "StateTable", "Presence", "Doings", "Warm", "WarmList", "SupportLog", "SupportSettings" };
    static readonly HashSet<string> DevClasses = new() { "DevWindow", "TuningWindow", "TimelineWindow", "HandDemoWindow", "FaceCaptureWindow" };
    static readonly HashSet<string> DevMembers = new() { "FloorProbe", "ToggleFreezeTest", "SayCumActors", "EmoteRecordCommand", "CaptureCommand", "SkeletonFinderCommand", "FaceRecordCommand", "RpCountCommand", "RpPropTest", "DrawLeadDebug" };

    /// <summary>不收进译文表的理由；null = 收。</summary>
    public static string? Why(Unit u) {
        var where = Path.GetFileNameWithoutExtension(u.Node.SyntaxTree.FilePath);
        if(!Compares(u) && (Extra.Contains($"{where}\t{u.Member}\t{Line.Out(u.Text)}") || Extra.Contains($"{where}\t*\t{Line.Out(u.Text)}") || Extra.Contains($"*\t*\t{Line.Out(u.Text)}"))) return null;
        var shown = Regex.Replace(u.Text, @"#{2,3}.*$", "", RegexOptions.Singleline);
        shown = Regex.Replace(shown, @"%[-+0-9.]*[dfsu]", " ");
        var spaced = Regex.IsMatch(shown, @"[A-Za-z]\W*[ \n]+\W*([A-Za-z]|\{\d)|\}\W*[ \n]+\W*[A-Za-z]");
        shown = Regex.Replace(shown, @"\{\d+[^}]*\}", " ").Trim();
        if(!Regex.IsMatch(shown, "[A-Za-z]")) return "无文字";
        if(u.Use == "compare") return "比较";
        if(IsOptionId(u)) return "设置项编号";
        if(u.Use.StartsWith("attribute:")) return "特性";
        if(Regex.IsMatch(u.Use, @"^call:(Plugin\.)?Log\.|^call:.*\b(ToString|TryParseExact|ParseExact|GetProperty|TryGetProperty|GetField|GetMethod|GetType|GetIpcSubscriber|GetIpcProvider|StartsWith|EndsWith|Contains|Equals|IndexOf|Split|PushID|GetManifestResourceStream|Combine|HeadTrace|LegTrace|HookFailed|BoneIndex|Int|Str|Num|Has|Idents|MetaStr|MetaNum|Phase|Hear)$|\b(log|sb|dpsLog!?)\.Append")) return "日志/反射";
        if(Regex.IsMatch(u.Text, "[{,]\\s*\"[\\w{}]*\"?:|^\\W*\"?\\w+\":|^\",")) return "JSON";
        if(u.Use == "throw" || u.Use.StartsWith("new:") && u.Use.EndsWith("Exception")) return "异常";
        if(InLog(u.Node)) return "日志";
        if(u.Use is "call:Time" || u.Member is "PerfStepOf" or "IpcTry" or "UpdateFloorProbe" or "ArmExamplesSolved" || u.Class == "ToyLink" && u.Use == "call:log") return "日志";
        var file = Path.GetFileNameWithoutExtension(u.Node.SyntaxTree.FilePath);
        if(LogFiles.Contains(file)) return "日志";
        if(DevFiles.Contains(file)) return "作者专用";
        if(DevClasses.Contains(u.Class) || DevMembers.Contains(u.Member)) return "作者专用";
        if(Technical.IsMatch(shown)) return "技术标识";
        if(!spaced && Identifier.IsMatch(shown)) return "技术标识";
        if(spaced && Regex.IsMatch(shown, @"^[a-z]+ [0-9.]+(, [a-z]+ [0-9.]+)*$")) return "技术标识";
        // “18+ fluids”“2 against 2”：数字开头的短语是给人看的
        if(Regex.IsMatch(shown, @"^[\d½]+\+? [a-z]{2,}") && !Regex.IsMatch(shown, @"^\d+ (cm|deg|min)$")) return null;
        if(!spaced && !Regex.IsMatch(shown, "[A-Z]") && !Shows.IsMatch(u.Use)) return "小写标识";
        return null;
    }

    // SettingsCatalog：每个设置项的编号（收藏、编辑器都按它找），常和标题是同一个词，只按参数位置分得开
    static bool IsOptionId(Unit u) => Path.GetFileName(u.Node.SyntaxTree.FilePath) == "SettingsCatalog.cs" && u.Use switch {
        "call:Toggle" or "call:Binding" or "new:" or "new:Option" => u.Arg == 2,
        "call:Permission" or "call:Note" or "call:PreviewColour" => u.Arg == 0,
        _ => false,
    };

    static bool InLog(SyntaxNode n) {
        for(var p = n.Parent; p is not (null or StatementSyntax or MemberDeclarationSyntax); p = p.Parent)
            if(p is InvocationExpressionSyntax i && Regex.IsMatch(i.Expression.ToString(), @"(^|\.)(Log\.(Debug|Info|Information|Warning|Error|Verbose|Fatal)|HeadTrace|LegTrace)$|\b(log|dpsLog!?)\.Append")) return true;
        return false;
    }
}

/// <summary>一行一条的写法：换行写成 \n，制表符写成 \t，反斜杠写成 \\。</summary>
static class Line {
    public static string Out(string s) => s.Replace("\\", "\\\\").ReplaceLineEndings("\\n").Replace("\t", "\\t");
    public static string In(string s) => Regex.Replace(s.TrimEnd('\r', '\n'), @"\\(.)", m => m.Groups[1].Value switch { "n" => "\n", "t" => "\t", var c => c });
}

static class Check {
    public static IEnumerable<(bool Bad, string What)> Of(Unit u, string zh) {
        var used = Emit.Split(zh, out var broken).Where(p => p.Hole >= 0).Select(p => p.Hole).ToList();
        if(broken) { yield return (true, "花括号不成对"); yield break; }
        foreach(var h in used) if(h >= u.Holes.Count) yield return (true, $"没有占位符 {{{h}}}");
        for(var i = 0; i < u.Holes.Count; i++) if(!used.Contains(i) && !Plural(u.Holes[i].Expr)) yield return (true, $"漏了占位符 {{{i}}}（{u.Holes[i].Expr}）");
        // ImGui 的 ID 部分必须一字不差
        string Id(string s) => Regex.Match(s, @"#{2,3}.*$", RegexOptions.Singleline).Value;
        if(Id(u.Text) != Id(zh)) yield return (true, $"## 后面的 ID 变了（原：{Id(u.Text)}）");
        // printf 式的格式（滑条的 "%.0f px"）
        string Fmt(string s) => string.Join(" ", Regex.Matches(s, @"%%|%[-+0-9.]*[dfsu]").Select(m => m.Value));
        if(Fmt(u.Text) != Fmt(zh)) yield return (true, "% 格式变了");
    }
    // 只管单复数的占位符（n == 1 ? "" : "s"）中文里可以不要
    static bool Plural(ExpressionSyntax e) {
        while(e is ParenthesizedExpressionSyntax p) e = p.Expression;
        return e is ConditionalExpressionSyntax c && c.WhenTrue is LiteralExpressionSyntax a && c.WhenFalse is LiteralExpressionSyntax b
            && a.Token.ValueText.Length <= 5 && b.Token.ValueText.Length <= 5 && Regex.IsMatch(c.Condition.ToString(), @"\b1\b");
    }
}

static class Emit {
    public static List<(string Text, int Hole)> Split(string zh, out bool broken) {
        var parts = new List<(string, int)>();
        var text = new StringBuilder();
        broken = false;
        for(var i = 0; i < zh.Length; i++) {
            var c = zh[i];
            if(c is '{' or '}' && i + 1 < zh.Length && zh[i + 1] == c) { text.Append(c); i++; continue; }
            if(c == '{') {
                var end = zh.IndexOf('}', i);
                if(end < 0 || !int.TryParse(zh.AsSpan(i + 1, end - i - 1), out var n)) { broken = true; return parts; }
                parts.Add((text.ToString(), -1)); text.Clear();
                parts.Add(("", n));
                i = end;
            } else if(c == '}') { broken = true; return parts; }
            else text.Append(c);
        }
        parts.Add((text.ToString(), -1));
        return parts;
    }

    /// <summary>inner：里面已套好译文的同一节点，占位符从它里面重新取。</summary>
    public static ExpressionSyntax Node(Unit u, SyntaxNode inner, string zh) {
        var holes = Units.Of((ExpressionSyntax)inner).Holes;
        var parts = Split(zh, out _);
        if(parts.All(p => p.Hole < 0)) return SyntaxFactory.ParseExpression(Quote(string.Concat(parts.Select(p => p.Text)), false) + (u.Utf8 ? "u8" : ""));
        var code = new StringBuilder("$\"");
        foreach(var (text, hole) in parts) {
            if(hole < 0) { var q = Quote(text, true); code.Append(q, 1, q.Length - 2); continue; }
            var h = holes[hole];
            var expr = h.Expr.WithoutTrivia().ToFullString();
            code.Append('{').Append(h.Expr is IdentifierNameSyntax or MemberAccessExpressionSyntax or InvocationExpressionSyntax or ParenthesizedExpressionSyntax ? expr : $"({expr})").Append(h.Suffix).Append('}');
        }
        return SyntaxFactory.ParseExpression(code.Append('"').ToString());
    }

    static string Quote(string s, bool braces) {
        var q = SymbolDisplay.FormatLiteral(s, true);
        return braces ? q.Replace("{", "{{").Replace("}", "}}") : q;
    }
}
