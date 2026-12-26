# 检查 ComfyUI Hub

在 Windows x64 上打开 PowerShell 7。除非另有说明，以下命令都在仓库根目录运行。测试目录 `build/checks` 与用户安装目录分开，完整安装的临时工作区可能占用数 GiB。

## 工作流依赖检查

从仓库根目录运行下列本机合成测试，无需启动 ComfyUI。快照测试使用临时目录联接。

```powershell
foreach ($suite in 'workflow_index','batch','resources','snapshot_copy') {
    .\.tools\analysis\python.exe -I -B -X utf8 "tests/verify_$suite.py"
    if ($LASTEXITCODE) { throw $suite }
}
```

真实样本验收使用已编译的 Debug 应用、下节的 `Invoke-HubUiCheck` 函数和已有测试库 `build/checks/local-experience`。只运行准备命令，无需运行本机服务测试。用户 JSON、插件和截图均保留在本机，仓库不分发。

1. 运行 `.\.tools\analysis\python.exe -I -B -X utf8 tests/prepare_experience.py workflow-deps` 建立一次性 CPU 库，已存在时跳过。将本次两个测试文件的副本放在 `build/checks/workflow-deps/待导入`。按文件名排序，第一份为含两个子图的视频工作流，第二份含四个画布标签。
2. 设置 `$env:HUB_TEST_PLUGINS` 指向已核对的五个插件的上级目录。运行 `Invoke-HubUiCheck workflow-deps`。第一次预览可能需要联网下载 Python 包。检查两种不启动的安装方式、手动声明间接依赖、移出并清理、仅移出和单插件卸载。日志在 `build/checks/workflow-deps/result.txt`，界面截图在 `build/screenshots/dependencies-*.png`。
3. 运行 `.\.tools\analysis\python.exe -I -B -X utf8 tests/verify_workflow_dependencies.py`。核对受管文件摘要、手动包和对照工作区，将清理前快照恢复成测试副本，比较原工作流、插件、包、补装记录和保护标记。

## Civitai 公开样本

使用开发用 Debug 程序和下节的 `Invoke-HubUiCheck`。样本清单 `tests/civitai-samples.json` 的键是公开版本号，记录项目号、原始文件 SHA-256 和预期图数。仓库不附工作流、模型或插件。按需从 `https://civitai.com/models/{model}?modelVersionId={version}` 取得对应版本的工作流原文件，放在 `build/checks/civitai-lab/{version}.data`。

1. 运行 `.\.tools\analysis\python.exe -I -B -X utf8 tests/prepare_civitai.py`，只校验本机已有归档，按归档中 JSON 顺序生成数字文件名。运行 `Invoke-HubUiCheck workflow-survey`，检查合成的来源冲突、改名、精简估算以及公开样本。对照 `build/checks/civitai-lab/survey.json` 检查每份文件的 `error` 及 `unknown`。全套为 11 份归档、37 份 JSON。
2. 实装只需版本 2879736 和 819999。准备好 `build/checks/local-experience` 后，仅在测试库不存在时运行 `.\.tools\analysis\python.exe -I -B -X utf8 tests/prepare_experience.py workflow-batch`。将 `$env:HUB_TEST_PLUGINS` 设为已核对的 ComfyUI-GGUF、ComfyUI-KJNodes 和 ComfyUI-VideoHelperSuite 本机目录的共同上级。此组测试依赖 KJNodes 声明 opencv-python-headless、VideoHelperSuite 声明 opencv-python。插件版本不同可能改变预期。
3. 运行 `Invoke-HubUiCheck workflow-batch`。在临时 CPU 库验证冲突提示、无服务安装、逐份移出、共享引用、手动保留、对照工作区和空间统计。允许解析和下载 Python 包。查看 `build/checks/workflow-batch/result.txt` 和 `build/screenshots/batch-*.png`。再次运行会新建另一份独立工作区。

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

## 安装与任务记录

先准备上面的 `local-experience` 和 Debug 程序。以下准备命令只复制 CPU 运行层和干净模板，工作区列表为空。每个模式仅在第一次使用前准备。安装与队列按钮会在测试目录真正创建工作区。默认使用已有的纯净 CPU 组合。仅在 install-test 中可选择 common 和 defaults，以内置镜像或官方源实际获取常用模板的两个小包。每一步返回窗口截图位置，可观察实际选择与状态。

```powershell
.\.tools\analysis\python.exe -I -B -X utf8 tests/prepare_experience.py install-test
function Invoke-InstallStep([string]$Step) { ./tests/try_home.ps1 -Mode install-test -Step $Step }
Invoke-InstallStep boot
Invoke-InstallStep 用纯净模板创建
Invoke-InstallStep 'name 日常练习'
Invoke-InstallStep cpu
Invoke-InstallStep 更改镜像
Invoke-InstallStep official
Invoke-InstallStep 保存并返回安装
Invoke-InstallStep 安装并创建
Invoke-InstallStep home
Invoke-InstallStep task
Invoke-InstallStep wait
Invoke-InstallStep 查看工作区
Invoke-InstallStep exit
```

`install-review` 另备独立副本。可用 `wide`、`narrow` 切换尺寸，`top` 点击顶栏，`row 2` 选择第二条记录，`task` 使用 Ctrl+J 的路由。实际 HTTP 下载与本地缓存复用分开验收，`global-tasks` 使用合成的进度回调核对速度、切页、记录归属和保存。

## 首页与工作流的手动试用

先按上一节准备 CPU 测试样本和 Debug 程序。已有 `local-experience` 时，仅在目标目录尚不存在时运行以下准备命令。测试使用独立的 `build/checks/home-review`，该目录的「日常创作」含两份内置节点样例。选择 `home-resume` 可另建两套空白区，从网页手动保存样例。两个模式都只从测试库复制干净的运行层。

```powershell
.\.tools\analysis\python.exe -I -B -X utf8 tests/prepare_experience.py home-review
./tests/try_home.ps1 -Step boot
./tests/try_home.ps1 -Step '查看需求|2'
./tests/try_home.ps1 -Step home
```

每次操作输出真实窗口截图的位置。测试入口用工作区名切换卡片，以按钮文字触发「查看需求」「刷新」「返回首页」「打开 ComfyUI」等，`|2` 表示同名按钮中的第二个。可选 `wide`、`narrow`、`screen`、`up`、`down`、`all`、`running`。在当前区手动给出 `start`，跳过确认框，以离线 CPU 预设启动并关闭自动外开。回到首页点「打开 ComfyUI」，测试将地址交给临时 Edge，避免干扰个人浏览器。

```powershell
./tests/try_home.ps1 -Step start
./tests/try_home.ps1 -Step 返回首页
./tests/try_home.ps1 -Step '打开 ComfyUI'
./tests/try_home.ps1 -Surface browser -Step boot
./tests/try_home.ps1 -Surface browser -Step open
```

浏览器入口需 Node 可加载 Playwright，且已安装 Edge。浏览器用 `-Surface browser`，在每张截图上找控件后，逐步给出 `-Step 'click X Y'`、`'key Escape'`、`'type 文件名'` 或 `screen`。若要从空白区验证保存，先用 `'file Harbor'` 或 `'file Citrus'` 经 Ctrl+O 选择测试 JSON，然后通过 Ctrl+S 分别保存为 `Harbor/Swatch` 和 `Citrus/Swatch`。回到首页核对两个目录，再从网页左栏 Workflows 打开指定文件。确认画布无误后由测试者单独点 Run。脚本不提交生成，页面响应中有任务 ID 时会一并输出。

| 样例 | 画布名称 | 输出 |
| --- | --- | --- |
| Harbor/Swatch.json | 海蓝 · Harbor | Hub_Harbor，96×64，#167CC0 |
| Citrus/Swatch.json | 柑橘 · Citrus | Hub_Citrus，64×96，#FF9833 |

完成后依次给出浏览器 `exit`、桌面 `stop` 和桌面 `exit`。再用桌面 `boot` 可查看工作区和阅读记录是否延续。使用空白区时各命令都加 `-Mode home-resume`。测试输出留在对应临时库的 `workspaces` 内，截图位于 `build/screenshots`。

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

## 本体版本与子图实参

Debug 模式的 `workflow-check` 覆盖普通画布、API、同一子图多实例、嵌套、代理控件、已知常量、动态输入、冲突来源和本体版本。用 `workflow-survey` 可对已有公开样本做离线回归。版本表只接受已核对的提交。以下命令读取上游本机 Git 标签和源码，不加载节点或执行插件。

```powershell
$checkout = Read-Host '上游 ComfyUI 本机 Git 目录'
.\.tools\analysis\python.exe -I -B -X utf8 scripts/verify-core-capabilities.py $checkout
```

对照数据位于 `src/Desktop/Services/Workflows/WorkflowCoreData.cs`。更新前先检查脚本的标签区间、节点注册方式、控件顺序和选项是否有移除，再用 `--emit` 比较。不要按工作流里某个节点的 `ver` 推断本体下限。

**可选的本机双文件验收**

只使用新的 `build/checks/capability-gpu-*` 测试库，设置 `HUB_TEST_LIBRARY` 为该库绝对路径。准备一个名为「同区图像和视频」的干净 CUDA 工作区，起始本体 0.41.0。把两份事先核对过的原始 JSON 副本放进库下的「待导入」，按文件名排序分别为 MiniMax H3 视频和 Moody MOSS 图片。逐步运行 `--smoke-features` 下列模式，等进程退出后核对返回码和库内的 `result.txt`。这些模式只编入 Debug 版。

| 模式 | 行为与核对点 |
| --- | --- |
| `workflow-compat` | 导入两份文件，核对 `moss_image`、`beta57`、单份和合并提示，以及进入版本页后组合未变。 |
| `workflow-compat-install` | `HUB_TEST_PLUGINS` 下需有已审核的 ComfyUI-PerfectVideoResolution、ComfyUI-Pixaroma、ComfyUI-QwenVL-Mod、rgthree-comfy 和 RES4LYF 目录。此步骤实际切换到 0.42.0，合并安装并检查快照，可能联网解析和下载依赖。 |
| `workflow-compat-encoder` | 检查补装入口不会默认安装。预览并确认安装 `imageio-ffmpeg`，检查手动保护。前三步检查服务从未启动。 |
| `workflow-compat-run` | 设置 `HUB_TEST_MODELS` 指向本机测试模型库。此步骤会启动 ComfyUI 并加载上述插件。等库中生成 `service.txt` 后，使用其中地址在受控客户端单独提交审阅过的执行图。按任务号和服务进程核对采样、输出及解码，完成后在测试库新建 `stop.txt` 结束。此模式本身不提交工作流。 |
| `workflow-compat-inspect` | 停止后复查原文件、参数覆盖与版本提示归并。可在同一测试库放入本次 `/object_info` 返回的 `service-nodes.json` 和实际提交的 `image.api.json`、`video.api.json` 节点字典。逐节点比较原图静态值与执行图值，回放数据只用于测试断言。 |

保存实际输出时记录替换的本机权重、提示词及启用分支。真实文件与服务响应不随仓库提供。首页独立合成库的 `home-review` 还支持 `moved-recent` 和 `recent-inventory`，分别检查已移走的文件不会误选另一份、盘点后首页与详情页结论一致。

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
