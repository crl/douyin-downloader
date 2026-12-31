# 抖音无水印下载

Windows 桌面工具，可从抖音、小红书和 X 的公开分享链接保存视频。支持保存抖音图集原图、小红书图文笔记中的图片，以及汽水音乐分享页公开提供的完整歌曲。

当前版本：**v1.0.3**

系统要求：Windows 10/11 x64。Release 包已自带运行时，不必单独安装 .NET。

## 功能

- 从完整分享文案中自动提取 `v.douyin.com` 短链或 `iesdouyin.com` 链接
- 支持小红书公开笔记的网页直链和分享文案，可下载视频或按笔记顺序保存图片
- 支持 `x.com` / `twitter.com` 的公开帖子，可保存照片、图集、动图和视频
- 支持汽水音乐单曲分享，显示歌手、封面、全曲时长和下载状态
- 视频可选 **1080p / 720p / 540p**
- 解析后显示封面、标题、作者、作品 ID
- 悬停封面显示播放按钮，点击后在封面区域内预览视频
- 记住上次保存目录（默认 `Downloads\抖音下载`）
- 同清晰度文件已存在时跳过下载
- 显示下载进度；下载完成后可在资源管理器中定位文件
- 启动后检查 GitHub Releases，有新版本时标题右侧出现红点，点击后可以更新

## 使用方法

### 1. 安装

到 [Releases](https://github.com/crl/douyin-downloader/releases) 下载 `DouyinDownloader-v*-win-x64.zip`，解压后运行 `DouyinDownloader.exe`。

### 2. 复制分享内容

在抖音 App 打开作品 → 分享 → 复制链接。得到的一般是一段带短链的文案，例如：

```
6- 长按复制此条消息，打开抖音搜索，查看完整视频。 https://v.douyin.com/xxxxxxxx/
```

整段贴进输入框即可，不必自己抠出 URL。也支持只粘贴纯链接。

小红书支持两种粘贴方式，链接中已有的 `xsec_token` 等参数请一并保留。

- **网页直链**　打开笔记，复制浏览器地址栏里的 `https://www.xiaohongshu.com/explore/笔记ID?…`。
- **分享文案**　在笔记的分享菜单中复制链接，把包含 `https://www.xiaohongshu.com/discovery/item/笔记ID?…` 的整段文字贴入，标题、数字和表情都可保留。

X 上复制的帖子链接可直接粘贴，带分享文案也可以。

- **照片**　纯图片帖用 `https://x.com/用户/status/数字` 按顺序保存全部图片。链接以 `/photo/2` 结尾时只保存指定图片。
- **视频与动图**　可以粘贴 `/video/1` 这样的链接。含视频的帖子未指定序号时，默认选择第一个视频或动图。
- **动图保存格式**　X 把动图作为 MP4 提供。程序可在本地转成循环 GIF，也可选择静态封面或原始 MP4。转换 GIF 需要将 `ffmpeg.exe` 放在程序目录或加入系统 PATH。未找到 FFmpeg 时默认保存 MP4，其他格式不依赖 FFmpeg。

汽水音乐支持单曲直链、`qishui.douyin.com/s/` 短链和整段分享文案。可复制 [ncsalfred《work on life》](https://www.qishui.com/share/track?track_id=7193428760652154882) 的链接试用。该曲实测可保存为 3 分 04.878 秒的完整 M4A。

歌曲卡片显示全曲时长。如果分享页只提供试听片段、要求额外权限或没有完整音源，卡片会显示原因并禁用下载。例如[李丽芬《爱江山更爱美人》](https://www.qishui.com/share/track?track_id=7168842430639409164)的分享页只提供 30 秒试听。当前支持保存原始 M4A 和 WAV 音频，使用 Windows 媒体功能解码校验全曲时长。

### 3. 解析并下载

1. 点击 **解析作品**
2. 确认封面、标题、作者无误
3. 视频可选择清晰度。汽水音乐单曲可在歌曲卡片查看完整音源是否可下载
4. 需要改保存位置时点 **选择目录**
5. 点 **下载**。视频还可悬停封面点击播放按钮预览
6. 完成后可用 **打开目录** 定位到文件

文件名大致为：

- 视频：`作者_标题_作品ID_清晰度.mp4`
- 动图：`作者_标题_作品ID.gif`
- 图集：`作者_标题_作品ID_01.jpg` …
- 汽水音乐：`歌手_歌名_曲目ID.扩展名`，扩展名按音频实际格式确定

保存目录会写入 `%LOCALAPPDATA%\DouyinDownloader\settings.json`，下次启动自动恢复。

输入框内可用 `Ctrl+V` 粘贴。

## 项目结构

```
douyin/
├── DouyinDownloader.slnx          # 解决方案
├── .github/workflows/release.yml  # 打 tag 后自动发布 Release
└── src/DouyinDownloader/          # WPF 主项目（.NET 8）
    ├── App.xaml                   # 应用入口与全局样式
    ├── MainWindow.xaml            # 主界面
    ├── UpdateWindow.xaml          # 版本更新提示
    ├── Assets/                    # 应用图标
    ├── Models/
    │   └── WorkInfo.cs            # 视频 / 图集 / 歌曲数据
    ├── ViewModels/
    │   └── MainViewModel.cs       # 解析、下载、预览、目录
    ├── Services/
    │   ├── DouyinClient.cs        # 提取链接、解析分享页
    │   ├── DownloadService.cs     # 保存视频、图集与歌曲
    │   ├── MediaClient.cs         # 按站点 Referer 下载媒体
    │   ├── UpdateService.cs       # 检查并安装新版本
    │   ├── MediaException.cs
    │   ├── DouyinException.cs
    │   └── Parsing/               # 按链接路由到独立解析器
    │       ├── ShareParserRouter.cs
    │       ├── DouyinShareParser.cs
    │       ├── QishuiShareParser.cs
    │       ├── XiaohongshuShareParser.cs
    │       └── XShareParser.cs
    └── Helpers/
        ├── AppSettings.cs         # 保存目录
        └── FileNameHelper.cs      # 文件名清理
```

解析流程：从文案取出链接 → 交给第一个认领该链接的解析器 → 读取作品信息 → 下载媒体。抖音和汽水音乐读取公开分享页，小红书读取公开笔记页的媒体信息。X 优先使用公开 embed 接口，收到 HTTP 403 等错误响应时，会将帖子 ID 发给第三方服务 FxEmbed 尝试获取视频信息。

## 本地构建

需要 Windows，以及 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（或更高、可 roll-forward 的运行时）。

```powershell
dotnet build DouyinDownloader.slnx -c Release
dotnet test DouyinDownloader.slnx -c Release
dotnet run --project src/DouyinDownloader/DouyinDownloader.csproj -c Release
```

自包含发布：

```powershell
dotnet publish src/DouyinDownloader/DouyinDownloader.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true
```

## 发布新版本

推送符合 `v*.*.*` 的标签后，GitHub Actions 会编译、打包 zip，并创建 Release：

```powershell
git tag v1.0.3
git push origin v1.0.3
```

也可在仓库的 Actions 里手动运行 **Release** 工作流。

## 说明

仅适用于公开可访问的分享链接。登录态、私密作品、直播等场景不支持。请只下载自己有权保存的内容，并遵守抖音用户协议与当地法律法规。
