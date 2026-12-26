# 检查 ComfyUI Hub

在 Windows x64 上打开 PowerShell 7。除非另有说明，以下命令都在仓库根目录运行。测试目录 `build/checks` 与用户安装目录分开，完整安装的临时工作区可能占用数 GiB。

## 本机体验检查

在 Debug 编译后运行。前三个检查只使用临时项目、合成任务和回环测试服务。`prepare_experience.py` 只读本地 CPU 测试样本的干净模板与共享层，在 `build/checks/local-experience` 新建两套工作区，不导入现有工作区。仅在该目录尚不存在时执行准备命令。该准备脚本需要本机现成的 CPU 测试样本。

```powershell
$hub = (Resolve-Path '.\build\bin\Debug\net10.0-windows\win-x64\ComfyUI.Hub.exe').Path
function Invoke-HubUiCheck([string]$Mode) {
    $process = Start-Process -FilePath $hub -WindowStyle Hidden -ArgumentList '--smoke-features',$Mode -PassThru -Wait
    if ($process.ExitCode -ne 0) { throw "UI test failed $Mode" }
}
Invoke-HubUiCheck service-probes
Invoke-HubUiCheck global-tasks
Invoke-HubUiCheck project-import
.\.tools\analysis\python.exe -I -B -X utf8 tests/prepare_experience.py
Invoke-HubUiCheck local-experience
```

最后一组会真实启停无插件的本地 ComfyUI CPU 服务。外部浏览器调用替换为计数器，不操作个人标签。图形页面渲染存放在 `build/screenshots`。

若已有 Node.js、Playwright 和 Microsoft Edge，可用 `Invoke-HubUiCheck local-browser` 替代最后一组。确保 Node 可解析 `require("playwright")`。这个可选检查把首次请求的地址交给临时无头 Edge，重启后刷新原标签，原端口被占用时在同一标签访问新地址。每一步都检查页面地址、画布可见性和标签数。测试不调用 Windows 默认浏览器关联，不使用个人浏览器配置。

## 合成工作区回归

在 Debug 构建后运行以下检查。首次运行用 `--fixture` 创建合成库，重复运行跳过该行。该命令拒绝覆盖已有目录。WPF 测试只操作 `build/checks/workflow-ui-08`，不启动插件或连接模型库。

```powershell
.\.tools\analysis\python.exe -I -B -X utf8 tests/verify_workflow_index.py -v
.\.tools\analysis\python.exe -I -B -X utf8 tests/verify_workflow_index.py --fixture
$hub = '.\build\bin\Debug\net10.0-windows\win-x64\ComfyUI.Hub.exe'
& $hub --smoke-features workflow-check
& $hub --smoke-features workflow-index
.\.tools\analysis\python.exe -I -B -X utf8 tests/verify_snapshot_copy.py -v
.\.tools\analysis\python.exe -I -B -X utf8 tests/verify_snapshot_copy.py --fixture
& $hub --smoke-features snapshot-copy
```

快照界面使用独立的 `build/checks/snapshot-ui-09`。恢复测试使用项目随附的 CPython 与带版本号的合成 torch 模块，核对启动器、解释器来源、导入路径、包版本和快照内容。它不覆盖张量计算或 GPU 推理。目录联接测试要求能在本机临时目录建立 NTFS 联接。

## 提交前检查

```powershell
.\scripts\build.ps1 -Test -Package
```

首次下载和还原完成后，可以加 `-Offline` 重跑。构建会重新展开 `.tools/analysis`。请先等使用这套解释器的脚本结束，避免 Windows 占用文件。

| 入口 | 覆盖范围 |
| --- | --- |
| [verify_downloads.py](verify_downloads.py) | 镜像、代理、下载校验、断点与重试 |
| [verify_releases.py](verify_releases.py) | 插件来源、版本约束、归档、快照和恢复 |
| [verify_batch.py](verify_batch.py) | 候选合并、依赖冲突、计划失效、运行中写入、回退、保护和旧记录 |
| [verify_resources.py](verify_resources.py) | 0.6 只读兼容与迁移、独立写入、运行锁、归档限额、间接依赖、跨 Python 引用和中断清理 |
| [verify_inventory.py](verify_inventory.py) | 通过发布程序检查临时目录。覆盖选中插件、间接依赖、冲突和只读盘点 |
| [package.py](../scripts/package.py) | 校验发布目录、便携包解压、随包资源和空库启动 |

## 可选的真实安装

```powershell
.\.tools\analysis\python.exe -I -B -X utf8 tests/verify_fresh_package.py
```

此测试需要联网获取 CPU 版 PyTorch 等依赖。它将解压后的程序放到新的 `build/checks/空库 首装` 下，在受限的系统搜索路径中安装两种模板并实际启动服务。下载中断后可对同一版本追加 `--resume`。不要把已有工作区放入该目录。

## 需要额外样本的回归

先完成一次项目构建。这些脚本从 `build/publish/ComfyUI-Hub/app/runtime` 使用与便携版一致的 uv、Python 安装包和模板资源。

- [prepare_versions.py](prepare_versions.py) 依赖本机现成的受管样本，按需复制一套共享层到新测试库。[verify_templates.py](verify_templates.py) 和 [verify_workspace_copy.py](verify_workspace_copy.py) 使用 CPU 测试库，后者还需要对应版本的本地 GGUF wheel。
- 使用 `--gpu-workflows` 准备 GPU 测试库。加入两份指定名称的工作流副本后，[verify_trials.py](verify_trials.py) 接受包含五个已审查插件的目录。它会安装依赖并运行插件。追加 `--reject` 可以测缺少指定节点时的失败回退。
- [Desktop](Desktop/) 里的窗口验收只编入 Debug 版。工作流回归先运行 `--smoke-features workflows`，再用上一项准备试装结果，以 `workflows-installed`、`trial`、`trial-view` 依次核对注册、安装、恢复和冲突提示。
- 这些可选测试依赖的本地程序、工作流、第三方插件、模型与离线安装包均不随仓库分发。请只在隔离的测试目录使用可信的样本，执行前先查看相应脚本的前置条件。

## 0.7.0 工作区隔离验收

在没有 `build/checks/工作区验收` 的开发目录，先完成一次 `-Test -Package` 构建，再按顺序运行。实测会下载公开的 GitHub 版本和 PyPI 包，在本机执行插件与 Python 包。请在可信的独立测试机或开发环境上操作。

```powershell
$python = '.\.tools\analysis\python.exe'
$hub = '.\build\publish\ComfyUI-Hub\ComfyUI.Hub.exe'
& $python -I -B -X utf8 tests/verify_versions.py $hub --prepare
& $python -I -B -X utf8 tests/verify_versions.py $hub --offline-reuse
& $python -I -B -X utf8 tests/verify_warehouse.py
& $python -I -B -X utf8 tests/verify_warehouse.py --prefix 复用验收 --offline
& $python -I -B -X utf8 tests/verify_python_switch.py
```

- [verify_versions.py](verify_versions.py) 在「图片创作」安装与更新 GGUF，核对仓库关联、版本锁、过期预览、本体切换、插件来源、工作流和快照恢复。以「稳定环境」为对照。
- [verify_warehouse.py](verify_warehouse.py) 复制两份工作区，在其中一个单独更换私有包 humanize 和公共依赖 colorama，核对实际导入版本与共享层，再恢复快照。在另一个工作区导入独立的测试插件，验证冲突拦截、回退和移出手动包。重复运行时指定不同的 `--prefix`。离线轮次禁用外部下载。
- [verify_python_switch.py](verify_python_switch.py) 创建 Python 3.12 对照，复制使用另一版本本体和 GGUF 的 Python 3.13 工作区。切换解释器后再回退，检查实际导入结果和另外三个工作区的记录。
- 生成「包管理 A」和「包管理 B」后，使用 Debug 版的 `--smoke-features resources` 检查仓库、包版本预览、历史去重和窄窗口布局。`resources-apply` 会在「包管理 A」执行一次安装。使用 `--smoke build/checks/工作区验收` 可以额外检查空库中的随附资源、硬件推荐和其他页面。实机截图保存在 `build/screenshots`。

上述脚本使用 Windows CPU 环境。另在 RTX 5070 上对已有受管环境的临时副本运行了 [probe_gpu.py](probe_gpu.py)，验证 PyTorch 2.9.1+cu130 的矩阵运算和 ComfyUI 0.41.0 启动。启动检查不向 ComfyUI 提交模型生成任务。

## 0.6.2 实测范围

Windows 桌面和 RTX 5070 上的实测使用 ComfyUI v0.41.0、Python 3.13.17 与 PyTorch 2.9.1+cu130。五个本机插件合并后新增 12 个私有包，两个插件的 OpenCV 依赖合用一份。临时服务核对通过 23 种后端节点、4 个选项和一组前端扩展。故意要求一个不存在的节点时，数据库与原版本目录集合保持不变。恢复快照后，之前添加的临时工作流仍保留在旧版本中。

同日五个远端仓库的预览需要 13 个新增包。远端仅验证了来源和依赖解析，完整启动使用已核对的本地版本。验收没有运行模型推理。
