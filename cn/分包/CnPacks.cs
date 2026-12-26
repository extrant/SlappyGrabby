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
using T = GrabbySlappy.Plugin.SettingsWindow;

namespace GrabbySlappy;

// 国服版的分包：音效和 RP 道具不在安装包里，进游戏后弹窗问要不要下载。没下载时其余功能照常。
// 上游代码里读音效、读道具的地方由 补丁.json 接到这里。
public sealed partial class Plugin {
    private CnPackStore cnPacks = null!;
    private CnPackWindow cnPackWindow = null!;
    private static volatile string? cnSoundFolder;   // 音效解压在哪；null：还没有
    private bool cnAsked, cnBareScene;
    private long cnLookedAt;
    private CnPackState[] cnWas = Array.Empty<CnPackState>();

    private CnPackEntry CnSounds => cnPacks.Entries[0];
    private CnPackEntry CnProps => cnPacks.Entries[1];

    // ---- 上游代码用的

    private static bool CnSoundsReady => cnSoundFolder != null;
    private static Stream? CnSound(string file) => cnSoundFolder is { } folder && Path.Combine(folder, file) is var path && File.Exists(path) ? File.OpenRead(path) : null;
    /// <summary>有哪些音效，写成上游内嵌资源的名字。</summary>
    private static HashSet<string> CnSoundNames() => cnSoundFolder is { } folder ? Directory.GetFiles(folder).Select(f => "GrabbySlappy.Sounds." + Path.GetFileName(f)).ToHashSet() : new();
    internal bool CnPropsMissing => CnProps.State != CnPackState.Ready;
    private const string CnPropsSay = "RP 道具包还没下载。输入 /slappy packs 下载。";
    private static readonly Dictionary<string, SlappyProps.PropRig> CnNoProps = new();

    // ---- 自己的

    private void CnPacksStart() {
        var root = Interface.GetPluginConfigDirectory();
        cnPacks = new CnPackStore(Path.Combine(root, "packs"), CnPackList.Address, CnPackList.Mirrors, CnPackList.MirrorList, new[] {
            new CnPackEntry(CnPackList.Sounds, Path.Combine(root, "packs", "sounds")),
            new CnPackEntry(CnPackList.RpProps, Path.Combine(root, "rpprops")),   // 上游解压道具包的地方
        }, said => Log.Warning($"[packs] {said}"));
        cnWas = cnPacks.Entries.Select(e => e.State).ToArray();
        CnFindSounds();
        windows.AddWindow(cnPackWindow = new CnPackWindow(this));
    }

    private void CnPacksStop() => cnPacks.Dispose();

    /// <summary>新版音效还没下载时，先用着旧版的。</summary>
    private void CnFindSounds() {
        if(CnSounds.State == CnPackState.Ready) { cnSoundFolder = CnSounds.Folder; return; }
        cnSoundFolder = !Directory.Exists(CnSounds.Root) ? null
            : Directory.GetDirectories(CnSounds.Root).Where(d => Path.GetFileName(d).Length == 12 && File.Exists(Path.Combine(d, CnPackStore.Marker))).MaxBy(Directory.GetLastWriteTimeUtc);
    }

    private void CnPacksStep() {
        var now = Environment.TickCount64;
        if(now - cnLookedAt > 3000) { cnLookedAt = now; cnPacks.Refresh(); }
        for(var i = 0; i < cnWas.Length; i++) {
            var entry = cnPacks.Entries[i];
            var state = entry.State;
            if(state == cnWas[i]) continue;
            cnWas[i] = state;
            if(state == CnPackState.Ready) {
                if(entry == CnSounds) CnFindSounds();
                CnToast($"{entry.Pack.Name}已装好，现在就能用。", NotificationType.Success);
            } else if(state == CnPackState.Failed && !cnPackWindow.IsOpen) CnToast($"{entry.Pack.Name}没有下载成功。输入 /slappy packs 重试。", NotificationType.Warning);
        }
        // 首次进游戏：问一次。之后不再自动弹，除非分包有了新内容
        if(cnAsked || !WorldSteady() || Conditions[ConditionFlag.InCombat] || Conditions[ConditionFlag.OccupiedInCutSceneEvent] || Conditions[ConditionFlag.WatchingCutscene]) return;
        cnAsked = true;
        if(cnPacks.Entries.Any(e => e.State == CnPackState.Missing && !cnPacks.Choices.Later.Contains(e.Pack.Sha256))) cnPackWindow.Show();
    }

    private static void CnToast(string text, NotificationType type) => Notifications.AddNotification(new Notification {
        Title = "Slappy & Grabby", Content = text, MinimizedText = text, Type = type, Minimized = false,
    });

    /// <summary>主窗口顶上的一行：没有音效时说明原因，下载时显示进度。</summary>
    private void CnPackNotice(float width) {
        var busy = cnPacks.Entries.FirstOrDefault(e => e.Busy);
        if(busy == null && CnSoundsReady) return;
        var text = busy != null ? $"正在下载{busy.Pack.Name}  {CnShare(busy) * 100:0}%" : "还没有声音：点此下载音效包";
        if(ImGui.Button($"{text}##cnpacks", new Vector2(width, 0))) cnPackWindow.Show();
        ImGui.Spacing();
    }

    /// <summary>RP 道具窗口：没下载道具包时显示这个。</summary>
    internal void CnPropsNotice() {
        ImGui.TextWrapped(CnProps.Busy ? $"正在下载 RP 道具包：{CnShare(CnProps) * 100:0}%" : $"RP 道具需要另外下载（{CnMb(CnProps.Pack.Size)}）。");
        if(ImGui.Button(CnProps.Busy ? "查看进度##cnprops" : "去下载##cnprops")) cnPackWindow.Show();
    }

    private static float CnShare(CnPackEntry entry) => Math.Clamp((float)((double)entry.Got / entry.Pack.Size), 0f, 1f);
    private static string CnMb(long bytes) => $"{bytes / 1e6:0.0} MB";

    private sealed class CnPackWindow : Window {
        private readonly Plugin plugin;
        private readonly FileDialogManager files = new();
        private string mirror, said = string.Empty;
        private CnPackStore Store => plugin.cnPacks;

        public CnPackWindow(Plugin plugin) : base("下载资源包###GrabbySlappyCnPacks", ImGuiWindowFlags.NoCollapse) {
            this.plugin = plugin;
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
            ImGui.TextWrapped(left.Length == 0 ? "资源包都装好了。" : "为了让插件装得更快，下面的资源包改为单独下载。不下载也能正常使用其他功能。");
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
