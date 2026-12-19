# PolarBearRecording

Windows 桌面录屏工具，C# WinForms 实现。DXGI 桌面复制采集画面，Media Foundation SinkWriter 编码 H.264/MP4，NAudio 采集麦克风与系统声音。

## 功能

- 1080p 桌面录制，输出 H.264 MP4
- 麦克风 + 系统声音混合录音
- 按 CPU/内存/显卡驱动年份自动分档：码率、帧率、硬件或软件编码
- 麦克风链路：高通滤波、50/60Hz 电源谐波陷波、自适应底噪门
- 非阻塞错误提示，采集失败时仅录制画面

## 环境要求

- Windows 10 / 11
- .NET 8 SDK（桌面开发）
- 不依赖外部 ffmpeg 或其他可执行文件

## 构建

命令行：

```
dotnet restore
dotnet build
```

或用 Visual Studio 2022 打开 `.csproj` 直接生成。

## NuGet 依赖

| 包 | 版本 | 用途 |
| --- | --- | --- |
| Vortice.Direct3D11 | 3.9.0 | 显卡纹理与桌面复制 |
| Vortice.DXGI | 3.9.0 | 桌面输出采集 |
| NAudio | 2.2.1 | 麦克风 / 系统声音采集与格式转换 |

## 项目结构

```
PolarBearRecording/                 # 解决方案文件夹（Git 仓库根）
├─ PolarBearRecording.slnx
├─ PolarBearRecording/
│   ├─ PolarBearRecording.csproj   # 工程文件与 NuGet 引用
│   ├─ Program.cs                  # 程序入口
│   ├─ Form1.cs                    # 主界面、采集、编码、音频链路
│   ├─ Form1.Designer.cs           # 窗体设计器分部类
│   ├─ Form1.resx                  # 窗体资源
│   └─ Properties/
├─ .gitignore
├─ README.md
└─ LICENSE
```

## 发布可运行版本

源码仓库只放源代码，编译产物（exe、DLL、pdb、deps.json、runtimeconfig）不提交。需要给普通用户提供可运行程序时，先本地发布再打包：

命令行（自包含，目标机器无需安装 .NET 运行时）：

```
dotnet publish -c Release -r win-x64 --self-contained true -o publish
```

`publish` 文件夹里是 exe + 依赖 DLL，将整个文件夹压缩为 `PolarBearRecording-v1.0-win-x64.zip`，上传到 GitHub 仓库的 **Releases** 附件中。

## 说明

- 仅支持 Windows（WinForms、DXGI、Media Foundation 均为 Windows 专有）
- 音频处理不做 AGC、压缩或软限幅，优先保留人声原始动态
- 低配机器上自动回退软件编码并降低码率与帧率

## 许可

MIT License，见 [LICENSE](LICENSE)。

（注：一部分内容由吴迪AI提供----吗？当然不是，我只是想要搞怪。但是在声音录制麦克风声音的时候可能有异常，这个降噪是我一直没有处理好的，还有很多的不足，所以说也希望大家可以参与开发进行修改和调整）
（But there might be some issues when recording microphone sound. I haven't really figured out the noise reduction yet, and there are still a lot of shortcomings. So I hope everyone can join in on the development to make adjustments and improvements.）
