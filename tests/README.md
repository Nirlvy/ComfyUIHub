# 检查 ComfyUI Hub

在 Windows x64 上打开 PowerShell 7。除非另有说明，以下命令都在仓库根目录运行。测试目录 `build/checks` 与用户安装目录分开，完整安装的临时工作区可能占用数 GiB。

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

## 0.6.2 实测范围

Windows 桌面和 RTX 5070 上的实测使用 ComfyUI v0.41.0、Python 3.13.17 与 PyTorch 2.9.1+cu130。五个本机插件合并后新增 12 个私有包，两个插件的 OpenCV 依赖合用一份。临时服务核对通过 23 种后端节点、4 个选项和一组前端扩展。故意要求一个不存在的节点时，数据库与原版本目录集合保持不变。恢复快照后，之前添加的临时工作流仍保留在旧版本中。

同日五个远端仓库的预览需要 13 个新增包。远端仅验证了来源和依赖解析，完整启动使用已核对的本地版本。验收没有运行模型推理。
