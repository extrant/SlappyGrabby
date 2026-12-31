using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Interface.Windowing;
using T = GrabbySlappy.Look;

namespace GrabbySlappy;

// 国服版的分包：音效不在安装包里，进游戏后弹窗问要不要下载。没下载时其余功能照常。
// 上游代码里读音效的地方由 补丁.json 接到这里。自己一套窗口、自己挂 Draw，尽量少碰上游代码。
internal static class CnPacks {
    private static readonly WindowSystem windows = new("GrabbySlappyCn");
    private static CnPackStore packs = null!;
    private static CnPackWindow window = null!;
    private static volatile string? soundFolder;   // 音效解压在哪；null：还没有
    private static bool asked;
    private static long lookedAt;
    private static CnPackState[] was = Array.Empty<CnPackState>();

    private static CnPackEntry Sounds => packs.Entries[0];
    internal static CnPackStore? Store => packs;

    // ---- 上游代码用的

    private const string SoundNames = "GrabbySlappy.Sounds.";
    internal static bool SoundsReady => soundFolder != null;
    /// <summary>按上游内嵌资源的名字取一个音效。</summary>
    internal static Stream? Open(string name) => soundFolder is { } folder && Path.Combine(folder, name[SoundNames.Length..]) is var path && File.Exists(path) ? File.OpenRead(path) : null;
    /// <summary>有哪些音效，写成上游内嵌资源的名字。</summary>
    internal static string[] Names() => soundFolder is { } folder ? Directory.GetFiles(folder).Select(f => SoundNames + Path.GetFileName(f)).ToArray() : Array.Empty<string>();
    /// <summary>/slappy packs</summary>
    internal static bool Command(string arg) {
        if(!arg.Equals("packs", StringComparison.OrdinalIgnoreCase) && arg != "分包") return false;
        window.Show();
        return true;
    }

    // ---- 自己的

    internal static void Start() {
        var root = Interface.GetPluginConfigDirectory();
        packs = new CnPackStore(Path.Combine(root, "packs"), CnPackList.Address, CnPackList.Mirrors, CnPackList.MirrorList, new[] {
            new CnPackEntry(CnPackList.Sounds, Path.Combine(root, "packs", "sounds")),
        }, said => Log.Warning($"[packs] {said}"));
        (CnLines.Prefixes, CnLines.Update) = (packs.Prefixes, token => packs.UpdateMirrors(() => { }, token));
        was = packs.Entries.Select(e => e.State).ToArray();
        FindSounds();
        windows.AddWindow(window = new CnPackWindow());
        Interface.UiBuilder.Draw += Draw;
    }

    internal static void Stop() {
        if(packs == null) return;
        Interface.UiBuilder.Draw -= Draw;
        windows.RemoveAllWindows();
        (CnLines.Prefixes, CnLines.Update) = (null, null);
        packs.Dispose();
    }

    private static void Draw() {
        Step();
        if(!GameGui.GameUiHidden) windows.Draw();
    }

    /// <summary>新版音效还没下载时，先用着旧版的。</summary>
    private static void FindSounds() {
        if(Sounds.State == CnPackState.Ready) { soundFolder = Sounds.Folder; return; }
        soundFolder = !Directory.Exists(Sounds.Root) ? null
            : Directory.GetDirectories(Sounds.Root).Where(d => Path.GetFileName(d).Length == 12 && File.Exists(Path.Combine(d, CnPackStore.Marker))).MaxBy(Directory.GetLastWriteTimeUtc);
    }

    private static void Step() {
        var now = Environment.TickCount64;
        if(now - lookedAt > 3000) { lookedAt = now; packs.Refresh(); }
        for(var i = 0; i < was.Length; i++) {
            var entry = packs.Entries[i];
            var state = entry.State;
            if(state == was[i]) continue;
            was[i] = state;
            if(state == CnPackState.Ready) {
                if(entry == Sounds) FindSounds();
                CnToast($"{entry.Pack.Name}已装好，现在就能用。", NotificationType.Success);
            } else if(state == CnPackState.Failed && !window.IsOpen) CnToast($"{entry.Pack.Name}没有下载成功。输入 /slappy packs 重试。", NotificationType.Warning);
        }
        // 首次进游戏：问一次。之后不再自动弹，除非分包有了新内容
        if(asked || !WorldSteady() || Conditions[ConditionFlag.InCombat] || Conditions[ConditionFlag.OccupiedInCutSceneEvent] || Conditions[ConditionFlag.WatchingCutscene]) return;
        asked = true;
        if(packs.Entries.Any(e => e.State == CnPackState.Missing && !packs.Choices.Later.Contains(e.Pack.Sha256))) window.Show();
    }

    private static void CnToast(string text, NotificationType type) => Notifications.AddNotification(new Notification {
        Title = "Slappy & Grabby", Content = text, MinimizedText = text, Type = type, Minimized = false,
    });

    /// <summary>主窗口顶上的一行：没有音效时说明原因，下载时显示进度。</summary>
    internal static void Notice() {
        if(packs == null) return;
        var busy = packs.Entries.FirstOrDefault(e => e.Busy);
        if(busy == null && SoundsReady) return;
        var text = busy != null ? $"正在下载{busy.Pack.Name}  {CnShare(busy) * 100:0}%" : "还没有声音：点此下载音效包";
        if(ImGui.Button($"{text}##cnpacks", new Vector2(ImGui.GetContentRegionAvail().X, 0))) window.Show();
        ImGui.Spacing();
    }

    private static float CnShare(CnPackEntry entry) => Math.Clamp((float)((double)entry.Got / entry.Pack.Size), 0f, 1f);
    private static string CnMb(long bytes) => $"{bytes / 1e6:0.0} MB";

    private sealed class CnPackWindow : Window {
        private readonly FileDialogManager files = new();
        private string mirror, said = string.Empty;
        private static CnPackStore Store => packs;

        public CnPackWindow() : base("下载资源包###GrabbySlappyCnPacks", ImGuiWindowFlags.NoCollapse) {
            mirror = Store.Choices.Mirror;
            Size = new Vector2(520, 430);
            SizeCondition = ImGuiCond.FirstUseEver;
            SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(420, 300), MaximumSize = new Vector2(4000, 4000) };
        }

        // 第一次弹出时在屏幕正中，每次打开都放到最前面：别被其他插件的窗口盖住
        public override void PreDraw() {
            var view = ImGui.GetMainViewport();
            ImGui.SetNextWindowPos(view.WorkPos + view.WorkSize / 2, ImGuiCond.FirstUseEver, new Vector2(.5f, .5f));
        }

        public override void OnOpen() { said = string.Empty; BringToFront(); }

        /// <summary>打开；已经开着就提到最前面。</summary>
        public void Show() { IsOpen = true; BringToFront(); }

        // 关掉窗口和点“以后再说”一样：不再自动弹。正在下载的继续
        public override void OnClose() {
            var later = Store.Choices.Later;
            lock(Store.Choices) foreach(var entry in Store.Entries) if(entry.State != CnPackState.Ready && !later.Contains(entry.Pack.Sha256)) later.Add(entry.Pack.Sha256);
            Store.Save();
        }

        public override void Draw() {
            files.Draw();
            var left = Store.Entries.Where(e => e.State != CnPackState.Ready).ToArray();
            ImGui.TextWrapped(left.Length == 0 ? "资源包都装好了。" : "为了让插件装得更快，音效改为单独下载。不下载也能正常使用其他功能。");
            ImGui.Spacing();
            foreach(var entry in Store.Entries) Row(entry);

            var idle = left.Where(e => !e.Busy).ToArray();
            if(idle.Length > 0 && ImGui.Button($"{(idle.Length > 1 ? "全部下载" : "下载" + idle[0].Pack.Name)}（{CnMb(idle.Sum(e => e.Pack.Size - e.Got))}）##cnall")) foreach(var entry in idle) Store.Download(entry);
            if(idle.Length > 0) ImGui.SameLine();
            if(ImGui.Button(left.Length == 0 ? "关闭##cnclose" : left.Any(e => e.Busy) ? "后台下载##cnclose" : "以后再说##cnclose")) IsOpen = false;
            if(left.Length == 0) return;
            ImGui.TextColored(T.Muted, "以后可以输入 /slappy packs 再打开这个窗口。");
            ImGui.Spacing();
            if(ImGui.CollapsingHeader("下载太慢或失败？##cnslow")) Slow(left);
        }

        private void Row(CnPackEntry entry) {
            var pack = entry.Pack;
            ImGui.PushID(pack.Id);
            ImGui.TextColored(T.Amber, pack.Name);
            ImGui.SameLine();
            ImGui.TextColored(T.Muted, CnMb(pack.Size));
            ImGui.TextWrapped(pack.About);
            var button = ImGui.CalcTextSize("继续下载").X + ImGui.GetStyle().FramePadding.X * 2;
            var bar = new Vector2(MathF.Max(60, ImGui.GetContentRegionAvail().X - button - ImGui.GetStyle().ItemSpacing.X), 0);
            switch(entry.State) {
                case CnPackState.Ready:
                    ImGui.TextColored(T.Teal, "已装好");
                    break;
                case CnPackState.Waiting:
                case CnPackState.Probing:
                case CnPackState.Downloading:
                    var (got, speed) = (entry.Got, entry.Speed);
                    ImGui.ProgressBar(CnShare(entry), bar, entry.State == CnPackState.Waiting ? "排队中" : $"{CnMb(got)} / {CnMb(pack.Size)}");
                    ImGui.SameLine();
                    if(ImGui.Button("暂停", new Vector2(button, 0))) Store.Halt(entry);
                    if(entry.State == CnPackState.Probing) ImGui.TextColored(T.Muted, "正在测速，挑最快的线路…");
                    if(entry.State == CnPackState.Downloading)
                        ImGui.TextColored(T.Muted, speed > 0 ? $"{entry.From}　{speed / 1e6:0.00} MB/s　约剩 {Left((pack.Size - got) / speed)}" : $"{entry.From}　正在连接…");
                    break;
                case CnPackState.Installing:
                    ImGui.ProgressBar(1f, bar, "正在校验并解压…");
                    break;
                default:
                    if(entry.Got > 0) ImGui.ProgressBar(CnShare(entry), bar, $"已下载 {CnMb(entry.Got)}");
                    if(entry.Got > 0) ImGui.SameLine();
                    if(ImGui.Button(entry.State == CnPackState.Failed ? "重试" : entry.Got > 0 ? "继续下载" : "下载", new Vector2(button, 0))) Store.Download(entry);
                    if(entry.Problem.Length > 0) {
                        ImGui.PushStyleColor(ImGuiCol.Text, T.Coral);
                        ImGui.TextWrapped(entry.Problem);
                        ImGui.PopStyleColor();
                    }
                    break;
            }
            ImGui.PopID();
            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();
        }

        private static string Left(long seconds) => seconds < 60 ? $"{seconds} 秒" : $"{(seconds + 59) / 60} 分钟";

        private void Slow(CnPackEntry[] left) {
            var choices = Store.Choices;
            ImGui.TextWrapped("默认会先测速，从最快的线路开始下载，中断后从断点继续。也可以指定一条，暂停后再继续即可生效。");
            ImGui.SetNextItemWidth(220 * T.Scale);
            if(ImGui.BeginCombo("下载线路", choices.Source.Length == 0 ? "自动" : choices.Source)) {
                if(ImGui.Selectable("自动", choices.Source.Length == 0)) { choices.Source = string.Empty; Store.Save(); }
                foreach(var name in Store.SourceNames) if(ImGui.Selectable(name, choices.Source == name)) { choices.Source = name; Store.Save(); }
                ImGui.EndCombo();
            }
            ImGui.SetNextItemWidth(220 * T.Scale);
            if(ImGui.InputTextWithHint("自定义镜像", "https://…/", ref mirror, 200)) choices.Mirror = CnPackStore.PrefixOf(mirror) != null ? mirror.Trim() : string.Empty;
            if(ImGui.IsItemDeactivatedAfterEdit()) Store.Save();
            if(mirror.Trim().Length > 0 && CnPackStore.PrefixOf(mirror) == null) ImGui.TextColored(T.Coral, "请填写以 https:// 开头的地址。");
            ImGui.Spacing();
            ImGui.TextWrapped("还是不行的话，复制链接用浏览器或下载工具下载，再导入压缩包（不用解压）。");
            foreach(var entry in left) {
                if(ImGui.Button($"复制链接：{entry.Pack.Name}##cncopy{entry.Pack.Id}")) { ImGui.SetClipboardText(Store.UrlOf(entry.Pack)); said = "链接已复制。"; }
                ImGui.SameLine();
            }
            if(ImGui.Button("导入压缩包…##cnimport")) {
                var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                files.OpenFileDialog("选择下载好的资源包", "压缩包{.zip}", (ok, paths) => {
                    if(!ok || paths.Count == 0) return;
                    said = "正在校验…";
                    Task.Run(async () => {
                        var all = new List<string>();
                        foreach(var path in paths) all.Add(await Store.Import(path));
                        said = string.Join("\n", all);
                    });
                }, Store.Entries.Length, Directory.Exists(downloads) ? downloads : null);
            }
            if(said.Length > 0) ImGui.TextWrapped(said);
        }
    }
}
