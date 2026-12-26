# Slappy & Grabby 国服汉化库

本仓库是 [CandyAppleUwU/SlappyGrabby](https://github.com/CandyAppleUwU/SlappyGrabby) 的 fork，用来给国服 Dalamud 提供汉化版（18+）。功能跟随上游，这里只维护译文和国服构建，许可证沿用上游的 GPL-3.0。

`source/` 是上游原样，**不要直接改里面的文字**：上游一天更新好几次，改了每次合并都会冲突。译文单独放在这里，构建时套上去。

| 文件 | 内容 |
|---|---|
| `strings/*.json` | 译文表，一个源文件一份。`en` 原文，`zh` 译文（空 = 未译，`null` = 有意保留原文），`in` 可给个别成员（`成员` 或 `成员 | 用处`）单独的译文，写 `null` 则该处保留原文 |
| `术语表.md`、`通用词.tsv` | 统一译名；通用词会自动填进新出现的同一文本 |
| `比较文本.json` | 代码拿来比较的界面文字，译文要两边一起换 |
| `补收.tsv` | 提取时会跳过全小写的单词（多半是内部标识）；其中真会显示给玩家的列在这里 |
| `补丁.json` | 少数光换文字解决不了的地方 |
| `GrabbySlappy.json` | 插件清单 |
| `分包/` | 音效、RP 道具的下载器和下载窗口（国服版自己加的代码），下载地址在 `分包.json` |
| `mirrors.json` | GitHub 镜像列表，插件会在线更新 |
| `Localizer/` | 提取、套用译文、打分包的工具 |

构建（需要 .NET 10 SDK 和装好的国服 Dalamud）：

```powershell
pwsh cn/build.ps1
```

游戏正从 `cn/out` 加载插件时，构建会让它自动重载。只想试编译就换个输出位置：`pwsh cn/build.ps1 -Out 文件夹`。

## 分包

完整安装包有 96.5 MB，在游戏里下载容易超时，所以拆成三份：

| 内容 | 大小 | 没有它会怎样 |
|---|---|---|
| 插件本体 `cn/out/GrabbySlappy/latest.zip` | 约 18 MB | |
| 音效包 `cn/out-packs/GrabbySlappy.Sounds.*.zip` | 约 11 MB | 功能照常，没有声音 |
| RP 道具包 `cn/out-packs/GrabbySlappy.RpProps.*.zip` | 约 68 MB | 拿不出、看不到 RP 道具，其余照常 |

- 首次进游戏会弹窗询问，选了“以后再说”就不再自动弹；`/slappy packs`、主窗口顶部和 RP 道具窗口都能再打开。
- 下载前同时向 GitHub 和各镜像要一小段文件，从最快的开始下（差不多快时优先直连）；太慢或断开就换下一条，从断点继续。
- SHA-256 校验通过才解压，所以镜像不可信也没关系；也可以用浏览器下载后导入。
- 镜像失效或有更快的，改 `cn/mirrors.json` 并推送到 `cn` 分支就行，不用发新版：插件下载前会取最新的列表，取不到就用上次的。只收 `https://` 地址，最多 8 个。
- 文件名带校验值，插件里写死了它要的是哪一个。内容没变的分包，更新插件后不用重新下载。

**发布顺序：先传分包，再发本体**，否则用户点下载会失败。分包都放在 `packs` 这个 Release 里，旧文件留着，没更新插件的人还要用：

```powershell
gh release upload packs (Get-ChildItem cn/out-packs/*.zip) --repo extrant/SlappyGrabby
```

同名文件已经在上面，说明内容没变，不用再传。

## 同步上游

合并 `upstream/main`、更新子模块，运行 `pwsh cn/build.ps1 -Update`，翻译新出现的条目（`zh` 为空的），再构建。译文里漏了占位符、改了控件 ID、比较文本没交代，构建都会报错。

上游仓库不含音效、牵绳模型和 RP 道具包，构建时从同版本的 `latest.zip` 里取出，只留在生成目录 `source-cn/` 和 `cn/out-packs/`，不提交。
