# Slappy & Grabby 国服汉化版

[Slappy & Grabby](https://github.com/CandyAppleUwU/SlappyGrabby) 的国服 Dalamud 汉化版，**仅限 18 岁以上**。原作者 CandyApple，许可证 GPL-3.0。

## 安装

游戏里输入 `/xlsettings` → **测试版**（Experimental）→ **自定义插件仓库**，添加下面的地址并保存，再到 `/xlplugins` 里搜索 **Slappy & Grabby**：

```
https://raw.githubusercontent.com/extrant/SlappyGrabby/cn/repo.json
```

打不开或下载太慢，换成走镜像的这条（二选一，不要都加）：

```
https://gh-proxy.org/https://raw.githubusercontent.com/extrant/SlappyGrabby/cn/repo-mirror.json
```

- 不能和原版同时安装。
- 音效单独下载：第一次进游戏会弹窗询问，之后用 `/slappy packs` 打开。RP 道具会在进游戏后自动下载，两者都会自动挑最快的线路。
- 设置：`/slappy`

## 更新

每两小时检查一次上游，有新版本就自动套上译文、编译并发布。上游新加的文字还没翻译时会显示英文。

**补翻译：** 打开 [cn/待翻译.tsv](cn/待翻译.tsv)，在第二列填上中文，提交到 `cn` 分支，几分钟后会自动发布新的修订版。写法和维护说明见 [cn/README.md](cn/README.md)，译名见[术语表](cn/术语表.md)。

## 致谢与授权

插件、音效、模型和图片的著作权归上游作者及各自的原作者。本仓库只维护译文和国服构建；每个版本译好的完整源码附在对应的 [Release](https://github.com/extrant/SlappyGrabby/releases) 里（`source-cn.zip`）。

快门声：InspectorJ（[www.jshaw.co.uk](https://www.jshaw.co.uk)）的 [“Camera Shutter, Fast, A.wav”](https://freesound.org/people/InspectorJ/sounds/360329/)，[CC BY 4.0](https://creativecommons.org/licenses/by/4.0/)，经过剪裁、转单声道和音量调整。
