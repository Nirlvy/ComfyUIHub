# ComfyUI Hub

**Windows x64 · 0.9.0 开发版**　[使用说明](docs/使用说明.md) · [构建与验收](#构建与验收) · [补齐工作流依赖](docs/使用说明.md#补齐工作流依赖) · [快照恢复](docs/使用说明.md#保存和回退)

开发分支增加了「工作区分析」、精简副本、快照时间线和从快照另建工作区。首页可按工作区查看服务就绪状态、核对实际启动命令，或[只读登记本机项目](docs/使用说明.md#登记本机项目)。已有 0.7.0 便携包不包含这些功能。验证范围见[开发台账](docs/tasks.md)。

ComfyUI Hub 是一款独立的 Windows 桌面启动器。在「工作区 → 工作流 → 工作区分析」勾选多份 JSON，可合并预览并安装插件和 Python 包，无需启动 ComfyUI。共用插件只装一次。移出工作流时，可预览哪些依赖能一起清理，哪些仍在使用。

[检查工作流](docs/使用说明.md#检查工作流)会分别列出本体版本问题和插件需求。展开「工作流参数」可看到子图传入值及被覆盖的控件原值。比如外层选择 `beta57`，内部控件保存的是 `simple`，Hub 会按 `beta57` 核对调度器来源。切换本体和补装插件都需要单独确认。

## 给不同工作区选不同版本

在「环境维护 → 资源仓库」下载 ComfyUI 本体和插件，或导入本地插件。下载本身不会替换现有工作区里的文件。首页选择本体，工作区管理 Python、PyTorch、插件和额外依赖。同一套工作区可以搭配多个本体版本。

例如工作区 A 和 B 都用 `humanize==4.12.0`。在 A 的「Python 包 → 按包名安装」输入 `humanize==4.13.0`，预览依赖和空间后确认。Hub 在独立目录验证变更。B 仍使用 4.12.0，A 可以从快照恢复。仓库会列出当前使用方、历史和快照引用。

| [查看各工作区使用的版本](docs/使用说明.md#使用资源仓库) | [安装前核对影响范围](docs/使用说明.md#按包名安装) |
| --- | --- |
| [![多个工作区使用不同包版本](docs/screenshots/resource-packages.png)](docs/screenshots/resource-packages.png) | [![从本机仓库切换版本的预览](docs/screenshots/package-preview.png)](docs/screenshots/package-preview.png) |

**从 0.6 升级前请先备份整个软件目录。** 0.7 首次写入管理库时会转换旧版记录。转换后请使用新版程序。详见[旧版升级步骤](docs/使用说明.md#第一次使用)。

## 从工作流开始

![工作流检查页面，左侧勾选插件，右侧显示试装范围](docs/screenshots/workspace-flow.png)

1. **创建工作区。** 复制纯净模板，或选择带 Custom Scripts 和 GGUF 的常用模板。根据硬件建议选择 Python、PyTorch 和 CUDA 组合，也可手动指定。首次安装需要联网获取依赖。
2. **检查 JSON。** 在首页点「检查工作流」。Hub 分开列出输出节点、参数要求、画布控件和旁路节点。可以指定 GitHub 仓库及提交，或使用本地插件目录和 ZIP。
3. **预览变更。** 合并解析勾选插件的依赖，列出包版本、依赖方、冲突和预计空间。默认先存快照再安装到当前工作区，也可装到新副本。两种方式都不启动服务。
4. **按需验证。** 只有选择「新建副本 · 启动临时服务验证」，Hub 才会在安装后启动 ComfyUI，检查节点、支持的选项和前端扩展。
5. **保留可用状态。** 创建带备注的快照。恢复前比较插件、依赖、工作流和标记，检查本机归档、共享运行环境和磁盘空间。恢复会生成一个新版本，旧版本仍可查看。
6. **整理工作区。** 默认只移出 JSON。选择「移出并清理」或「卸载插件」时，先核对预览中的移出清单和保留原因。[清理规则](docs/使用说明.md#移出工作流或卸载插件)

| 预览变更 | 副本验证 | 快照差异 |
| --- | --- | --- |
| [![插件与依赖](docs/screenshots/workspace-review.png)](docs/screenshots/workspace-review.png) | [![节点和选项验证结果](docs/screenshots/workspace-success.png)](docs/screenshots/workspace-success.png) | [![恢复前的内容比较](docs/screenshots/workspace-snapshot-diff.png)](docs/screenshots/workspace-snapshot-diff.png) |

**请只安装可信来源的插件。** 静态检查和预览不会运行插件。试装与日常启动会以当前用户权限执行插件代码。节点验证不提交生成任务，模型和画布效果需要在 ComfyUI 中确认。

## 工作区和共享资源

| 范围 | 内容 |
| --- | --- |
| 按内容复用 | 相同的 Python、PyTorch、公共依赖、本体归档、插件归档和已校验的安装包 |
| 各工作区独立 | 当前运行组合、插件工作目录、私有包、工作流、输入、输出、日志和版本历史 |
| 全局设置 | 启动预设、多个模型目录、下载镜像和代理 |
| 本机快照 | 依赖原有共享运行环境与归档。不能单独作为跨机器备份 |

## 构建与验收

在 Windows x64 上用 PowerShell 7 进入仓库根目录，执行以下命令。

```powershell
.\scripts\build.ps1 -Test -Package
```

脚本会按固定版本下载并校验 .NET SDK、独立管理 Python、uv、运行时安装包和 ComfyUI 资源。构建缓存保存在 `.tools`。依赖全部缓存后可加 `-Offline`。仓库不包含模型、用户工作流和已安装的运行环境。

- 可执行文件位于 `build/publish/ComfyUI-Hub/ComfyUI.Hub.exe`。日常使用建议完整解压 `dist/ComfyUI-Hub-0.7.0-win-x64.zip` 到固定的可写目录，运行根目录的 `ComfyUI.Hub.exe`。请保留旁边的 `app` 目录。
- `-Test` 检查下载、版本管理、试装、快照和只读盘点。`-Package` 还会重新解压，验证运行时资源和空工作区。真实首装、第三方插件与显卡测试需单独执行，见[测试说明](tests/README.md)。
- 已安装的工作区记录了绝对路径。升级前请先停服并备份，按[旧版升级步骤](docs/使用说明.md#第一次使用)在原目录更新。

## 源码导航

| 路径 | 职责 |
| --- | --- |
| [src/Desktop](src/Desktop/) | C#、WPF UI 和 .NET 10。工作区界面、工作流解析、任务队列与运行日志 |
| [src/Backend](src/Backend/) | 独立管理 Python。安装、依赖解析、版本与快照事务、临时服务检查 |
| [scripts](scripts/) | [构建脚本](scripts/build.ps1)与[打包校验](scripts/package.py) |
| [tests](tests/) | Python 回归脚本和只在 Debug 构建中编入的 WPF 窗口测试 |
| [docs](docs/) | [使用说明](docs/使用说明.md)和[实机截图](docs/screenshots/) |
