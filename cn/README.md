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
| `Localizer/` | 提取、套用译文的工具 |

构建（需要 .NET 10 SDK 和装好的国服 Dalamud）：

```powershell
pwsh cn/build.ps1
```

同步上游：合并 `upstream/main`、更新子模块，运行 `pwsh cn/build.ps1 -Update`，翻译新出现的条目（`zh` 为空的），再构建。译文里漏了占位符、改了控件 ID、比较文本没交代，构建都会报错。

上游仓库不含音效、牵绳模型和 RP 道具包，构建时从同版本的 `latest.zip` 里取出，只留在生成目录 `source-cn/`，不提交。
