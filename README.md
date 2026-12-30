# CascadedEngine

多后端渲染引擎：可插拔图形后端（D3D12 / Vulkan），Render Graph（GPUGraph）帧编排，C# 脚本与网页编辑器坐在原生直绑表面之上。

## 构建与测试

构建唯一入口是项目脚本（不要手敲 ninja/cmake）：

```
python build.py --config Debug
```

Windows 默认自动查找 Visual Studio 并调用 vcvars64。已有 x64 开发者命令行环境时，可在当前会话设 `CASCADED_USE_DEV_SHELL=1`，保留现有 PATH、INCLUDE 和 LIB。需能直接找到 cl、link、rc、cmake 和 ninja。用 `python Tools/test_build_environment.py` 验证两种模式的选择。

首次配置前可设置 `DOTNET_ROOT` 指向含 win-x64 Host pack 的 .NET SDK。找不到时继续查找系统安装目录。`CALIB_CLANG_DIR` 可指定包含 `bin/x64/libclang.dll`、`lib/x64/libclang.lib` 与 `include/clang-c` 的 LLVM 根目录，CodeGen 已有的 CMake 缓存优先。

产物在 `out/build/x64-debug/bin/`。测试三层：

- `CoreTests.exe` —— 纯逻辑（序列化/哈希/反射/绑定形状）。
- `GPUBackendTester.exe --backend vulkan|d3d12 --list|--test <名>|--headless <N>` —— 后端/集成。
- `Tools/check_*.py` + `Tools/CodeGen/check_*.py` —— 进程级断言。

首次运行 GPU 回归前，使用 `build.bat --config Debug --render-fixtures` 构建测试工程。日常双后端 GPU 回归运行 `python Tools/run_gpu_regression.py`，默认离屏绘制并监测弹窗和前台激活。需要验证真实呈现和窗口交互时运行 `python Tools/run_gpu_regression.py --suite desktop`。每轮单独保存报告，默认每个后端限时 240 秒、日志上限 64 MiB。测试分层与清单见 [`docs/testing.md`](docs/testing.md)。

## 文档导航

从 [引擎设计手册](docs/design.html) 开始。用浏览器打开本地 HTML 即可离线阅读，支持正文搜索、交互式稀疏集示例和性能对照。

| 想找什么 | 去哪 |
|----------|------|
| 架构与模块索引（含 CodeGen 绑定生成器） | [`docs/architecture.md`](docs/architecture.md) |
| 项目往哪走（阶段与方向） | [`docs/ROADMAP.md`](docs/ROADMAP.md) |
| 跨 change 欠账 | [`docs/backlog.md`](docs/backlog.md) |
| 设计笔记（探索结论，不构成要求） | [`docs/notes/README.md`](docs/notes/README.md) |
| 生效规范 / 正在做的改动 / 做完的改动 | `openspec/specs/` / `openspec/changes/` / `openspec/changes/archive/` |
| C# 工程如何绘制游戏和 SceneView | [工程管线 API 与示例](docs/project-rendering.md) |
| 如何组合托管游戏模块 | [登记、依赖与会话生命周期](docs/game-modules.md) |
| 如何使用可选 ECS | [实体、组件查询与移动示例](Packages/Ecs/README.md) |
| 测试怎么写 | [`docs/testing.md`](docs/testing.md) |
| 崩溃转储调试 | [`docs/debugging.md`](docs/debugging.md) |
| 试过并失败的做法 | [`docs/failed-approaches.md`](docs/failed-approaches.md) |
| 工作规则（agent） | [`CLAUDE.md`](CLAUDE.md) · [`AGENTS.md`](AGENTS.md) |
| 无人值守批量执行 change 规范 | [`docs/unattended-batch-guide.md`](docs/unattended-batch-guide.md) |
| 模块对外文档 | [`Tools/CodeGen/README.md`](Tools/CodeGen/README.md) · [`CSharpHost/README.md`](CSharpHost/README.md) · [`EditorWeb/README.md`](EditorWeb/README.md) |

## 关键约定

- **C# 绑定一律由 CodeGen 生成**（`CA_BIND` 接口 → C ABI + C# 包装），不引外来生成器；愿意暴露的是 renderBackend 抽象，不是裸 Vulkan/D3D12。
- **统一内容根 `CAResources/`**：shader/图/模型/用户脚本混放，脚本也是资源。
- **代码与文档同批**：立项 / 完成 / 归档时按 [`CLAUDE.md`](CLAUDE.md)「功能生命周期文档同步」表同步对应文档（ROADMAP / architecture / testing / backlog / 模块 README），缺文档同步视作未完成。
- 要求算不算数的顺序：`openspec/specs/`（生效）→ `openspec/changes/<change>/specs/`（增量）→ `docs/notes/*.md`（仅设计笔记）。
