# 架构决策记录（ADR）

重大取舍的决策与理由。改变决策时在此追加新条目说明为什么，不删旧条目。

## ADR-001：暂不按模块拆分 Framework.asmdef（2026-07）

**状态**：已决策（暂不拆分）。

**背景**：Framework 运行时是单一 asmdef（200+ 源文件）。拆分为
Framework.Core / Network / Resource / UI / … 多程序集的收益是增量编译提速与
层间依赖编译期强制；诉求在 P2-B 评估中提出。

**决策**：现阶段**不拆**，理由按权重排序：

1. **解耦成本前置且巨大**：`GameEntry` 静态门面被全部模块引用，模块间存在大量
   横向互调（Analytics↔Sdk 渠道维度、ErrorCenter→Tips/Event、RemoteConfig→HotUpdate
   版本比较、Save→Serialization）。拆程序集必须先把这些互调抽成接口 + 组合根注入，
   改动面覆盖几乎每个文件，而框架当前正处于能力快速补齐期——拆分会冻结迭代数周。
2. **收益当下不成立**：单程序集全量编译在当前规模下仍是秒级；框架由单人/小团队
   维护，无并行改不同模块的合并冲突之痛。
3. **连带成本**：InternalsVisibleTo、MSBuild 验证流程、HybridCLR 程序集配置、
   测试 asmdef 引用、UPM 包结构全部要跟着动，且拆错边界的返工代价高于晚拆。

**已有替代手段**（守住拆分想守的东西）：

- 目录 + 命名空间即模块边界（Framework.Network / Framework.Save / …）；
- `.editorconfig` + 深度校验器 + 测试守规范；
- 新抽象层（Http/Serialization/Storage/Pooling）已按"接口 + Shared 注入点"成型，
  未来拆分时这些天然是程序集边界。

**重新评估的触发条件**（满足任一即重开本决策）：

- 脚本改动后的编译等待成为日常痛点（经验阈值：>15 秒且每日多次）；
- 框架由 ≥3 人并行维护，模块间合并冲突高频出现；
- 需要对外发布裁剪版包（例如只要 Network+Resource 不要 UI）；
- 业务项目要求把某模块热更化（进 HybridCLR 热更程序集组）。

**拆分时的建议切法**（留给未来）：先切叶子（Serialization → Http → Storage，
它们已零横向依赖），再切 Network/Save/Analytics，最后处理 GameEntry 门面
（拆成 per-module 注册 + 服务定位）；每切一刀跑全量门禁。

## ADR-002：分层拆分启动——Framework.Foundation 先行（2026-07）

**状态**：已实施（第一、二步完成；第三步仅做 3a 去环，3b/3c 挂起）。部分修订
ADR-001：per-module 全拆维持挂起，但**分层拆分**按下述路线启动。依赖链现为
`Runtime → Kernel → Foundation` 三层单向、编译期强制；运行时 18 模块经 3a 去环后
folder 依赖图为无环 DAG。

**动机**：架构长期健康——趁规模小把层间依赖固化为编译期约束，防止继续糊；
无 ADR-001 所列外部触发（编译耗时/多人/裁剪/热更均未命中）。

**实测修正 ADR-001 的两个判断**：

1. "改动面覆盖几乎每个文件"不成立——`GameEntry.X` 全部 124 处引用中约半数是
   模块经门面取自己，真正模块互调约 60 处、集中在 9 个服务上；
2. 依赖扫描必须以编译验证为准——`using` 扫描抓不到根命名空间 `Framework`
   下类型的无 using 引用（本次 Pooling 即栽在 `GameLog`/`IPoolable` 上）。

**第一步（本次）**：`Serialization / Http / Storage / Enum` 四个零依赖目录经
**asmref 聚合**进新程序集 `Framework.Foundation`（asmdef 落在 `Foundation/`，
各目录放 `.asmref`，目录结构与命名空间零改动）；`Framework` 引用它。
外部引用仅 UniTask。零代码改动，MSBuild 双程序集编译验证通过。

**本轮未进 Foundation 的候选及原因**：

- **Pooling**：`ObjectPool` 引用根命名空间的 `GameLog`（Utils）与 `IPoolable`
  （Resource 目录）——待解绳结：日志改注入或下沉、`IPoolable` 归属移入 Pooling；
- **Utils**：`PerfHud` 直连 `Core.GameEntry`，且混杂纯工具（StableHash/MD5Util）
  与 Unity 调试件（RuntimeConsole/UIExtensions），需先按性质拆开。

**后续路线**（每步独立提交、全量门禁）：

- 第二步：`Framework.Kernel`（FrameworkComponent / MonoSingleton / Event /
  Timer / AppConfig / Telemetry / ErrorCenter），唯一手术是 ErrorCenter→Tips
  反转为事件订阅；
- 第三步（挂起，沿用 ADR-001 触发条件）：Boot 提取（GameEntry/LaunchFlow/
  LoginFlow 上移为组合根，命名空间不变故业务侧零改动）+ Runtime 按模块拆；
  平时顺手做的准备：门面自引用改直连、NetworkWaitingUI/ReconnectPanel 归属
  理顺、确认 Analytics↔Sdk 实为单向。

### 第二步实施记录：Framework.Kernel（2026-07-08）

**状态**：已实施。新增程序集 `Framework.Kernel`（asmdef 落 `Kernel/`），依赖链
自此为 `Runtime → Kernel → Foundation` 三层单向，编译期强制。

**归入 Kernel 的成员**：`Kernel/`（FrameworkComponent / MonoSingleton / Singleton /
AppConfig / AppConfigAsset / TelemetryErrorCodes / Errors / Telemetry.CrashReporter）
+ `Event/`（asmref）+ `Timer/`（asmref），共 15 个源文件。

**GameLog 一并下沉 Foundation**：`FrameworkComponent`/`ErrorCenter`/`EventManager`/
`TimerManager`/`CrashReporter` 均依赖 `GameLog`，若 GameLog 留在 Framework 则
Kernel 反向依赖 Runtime，闭环。故把 `GameLog.cs` 从 `Utils/` 移到新目录
`Logging/`（asmref → Foundation）——这正是 ADR-001 预判、第一步 Pooling 栽跟头
坐实的那个绳结。GameLog 移动经 `git mv`（.meta GUID 保留，引用不断）。

**唯一手术：ErrorCenter 反转为零上行依赖**（此前 `ErrorCenter` 直连
`GameEntry.Tips`/`GameEntry.Event`/`GameEntry.Analytics`，是 Kernel 化的硬绳结）：

1. 埋点：`ErrorCenter`（Kernel）不再 `GameEntry.Analytics.Track`，改为暴露
   `event Action<ErrorDecision> ErrorReported`（同码 60 秒限流后触发），由组合根
   GameEntry 订阅转发埋点；限流状态仍属 ErrorCenter，职责不外泄。
2. 呈现：`DefaultErrorPresenter`（依赖 Tips/Event/GameEntry）从 ErrorCenter.cs
   **上移**到 Framework 层新文件 `Core/DefaultErrorPresenter.cs`；Kernel 内仅保留
   仅日志的兜底 `LoggingErrorPresenter`。真正 UI 呈现器由 GameEntry 经
   `SetPresenter` 注入。行为等价（Toast/弹窗降级/登出维护广播全保留）。
3. 副产：埋点上报此前在纯单测中因 `GameEntry.Analytics` 为 null 无法断言，反转后
   经 `ErrorReported` 事件可直接验证，限流单测已补上强断言。

**未纳入 Kernel 的近邻及原因**：`GameMessage`/`EventDefine` 含业务语义消息码，
但与 `EventManager` 同目录同程序集不可分割，随 Event 一并入 Kernel（可接受：它们
是纯枚举/常量，无行为、无上行依赖）。

**验证**：编辑器占锁，手工重建 6 个 csproj（Foundation/Kernel/Framework/Editor/
两个 Tests）+ Assembly-CSharp，MSBuild 全绿；Kernel、Foundation **单独**重建
（仅引用下层）通过，反证零上行依赖真实成立。asmdef 引用侧同步更新：Framework /
Editor / 两个 Tests 均加 `Framework.Kernel` 引用（Editor 用 AppConfigAsset、测试用
ErrorCenter/EventManager/TimerManager）。

**第二步后仍在 Framework 层的原 Core 成员**：GameEntry / LaunchFlow / LoginFlow /
Auth / Privacy / VersionDisplayHelper 等——它们是组合根与业务编排，正是第三步
Boot 提取的对象，本步不动。

### 第三步依赖分析与 3a 实施记录：去环（2026-07-08）

**决策**：第三步范围收敛为 **3a（去环 + 门面自引用核查）**，不新增程序集；
3b（Framework.Boot 提取）、3c（18 路 per-module 拆分）维持挂起，仅在 ADR-001
触发条件出现时重启。动机仍为长期健康、无外部触发；结论：3a 拿走绝大部分结构
健康收益，3b/3c 在当前规模 ROI 存疑，边界留到真有需求时沿 DAG 一刀切。

**依赖分析结论**：拿掉 Foundation/Kernel 两底层后，18 个运行时模块**本身是
无环 DAG**，仅被 4 个"放错模块的跨层文件"打破成 4 个环——每个环的成因都相同：
一个视图/编排文件被塞进了本该在其下层的服务模块里。

| 环 | 唯一肇事文件 | 原模块 |
|---|---|---|
| Network→UI | `NetworkWaitingUI.cs` | Network |
| UI→Network、UI→Auth | `ReconnectPanel.cs` | UI |
| Auth→UI | `LoginAuthPopupPresenter.cs` | Core/Auth |
| Privacy→Analytics/RemoteConfig | `PrivacyCompliance.cs`（RTBF 编排器）| Core/Privacy |

**3a-去环（已实施）**：4 个肇事文件经 `git mv` 上移到 `Core/Composition/`
并按职责细分：`UIAdapters/` 承接 Network/Auth 与 UI 的跨模块适配，
`Privacy/` 承接 RTBF 本地抹除编排（同属 Framework 程序集、命名空间不变、prefab
按 .meta GUID 绑定不断），故零代码改动、零引用破坏。此后各服务模块目录不再含上行依赖文件，folder 依赖图成真 DAG
——这是未来沿 DAG 切 asmdef 的强制前置。

**规划期两处误判，经读码/编译更正**：

1. `PrivacyConsent → Analytics` 不存在——那些 `GameEntry.Analytics.CollectionEnabled`
   仅在 XML 文档注释的 `<code>` 示例里；实际代码只广播 `PrivacyConsentChanged`
   事件，Analytics 侧已正确订阅（`AnalyticsManager.RegisterPrivacyConsentListener`）。
   故 consent 层本就无环、无需事件反转；Privacy 的环纯由 `PrivacyCompliance`
   编排器与低层 `PrivacyConsent` 同目录造成，移走编排器即解。
2. "门面自引用清理"实为空操作——排查确认**没有任何 Manager 在自己的文件里调
   `GameEntry.<自己>`**（真自引用为零）。残留的 `GameEntry.X` 调用只有三类：
   ① 文档注释示例（业务的合法公共 API 用法，应保留）；② 真实跨模块边界
   （即 DAG 的边，保留至 3b DI）；③ 模块内兄弟类取本模块 Manager（如 Resource
   的 `GameObjectPool`/`AddressableGameObjectProvider`、Stage 的 Navigation→Manager、
   `InputBlockScope`）——它们走门面只因 Manager 无 `.Instance` 访问器，消除需引入
   实例访问器/构造注入，属 3b 范畴，本步不强行改。

**3a 后的门面定性**：`GameEntry.X` 是**对外公共 API**（业务/热更程序集 ~13 处
合法使用），不删；能拆程序集的前提是把"框架模块内部"的跨模块门面互调换成注入，
那是 3b 的核心工作量（ADR-001 所称"几周冻结"的真实来源）。

**验证**：编辑器占锁，MSBuild 重建 Framework + EditMode 测试全绿。

## ADR-003：单例访问命名规约 `.Instance` vs `.Shared`（2026-07）

**状态**：已决策。规约成文，后续新增照此判定；不改存量。

**背景**：代码里两种静态单例访问名并存，一度被疑为不一致。排查确认是**两种刻意区分
的模式**，非随意混用：

| | `.Instance` | `.Shared` |
|---|---|---|
| 基座 | `Singleton<T>` / `MonoSingleton<T>` 基类 | `static` 持有类（HttpClients / FileStorages / …） |
| 返回 | 具体类型 | **接口**（IHttpClient / IFileStorage / ISecureStorage / …） |
| 可替换 | 否——自造、自管生命周期的硬单例 | **是——带 setter / SetBackend 注入缝**，测试/宿主可换实现 |
| 存量 | `GameEntry`、`SaveManager` | Http / Storage / Serialization / SecureStorage / ErrorCenter / ErrorCodeRegistry / AnalyticsSchema |

**决策**：**保留区分，写成规约，不统一命名**。

- **`.Shared`** = 某**抽象/接口的可替换共享默认**，<b>必须</b>配注入点（属性 setter 或
  `SetBackend`）。对齐行业惯例：.NET `ArrayPool<T>.Shared` / `MemoryPool<T>.Shared`、
  Apple `URLSession.shared`。看到 `.Shared` 即知"此处可注入 mock"。
- **`.Instance`** = 具体**硬单例**（不可替换、拥有生命周期）。看到 `.Instance` 即知"别想换"。

**为何不统一成 `.Instance`**（曾被提议）：把 `.Shared` 改名 `.Instance` 是**降级**——
抹掉"可注入"信号、对接口的可替换默认叫 Instance 语义即错、破坏大厂惯例、94 处调用 +
公共 API 大改换负价值。真正的问题不是命名而是"规约没成文"，本 ADR 即补此。

**判定规则（新增代码照此）**：
- 该类型是**接口/抽象的可替换默认**、需要测试注入 → `X.Shared` + 注入 setter。
- 该类型是**具体硬单例**（一份、不可换、有生命周期）→ `X.Instance`。
- 框架 Manager 经组合根 `GameEntry.X` 暴露为**对外公共 API**，此为第三种、不受本 ADR 改动。

**连带决策（供 3b 门面解耦用）**：给框架 Manager 增 `.Instance` 访问器时用 `.Instance`
（它们是 GameEntry 拥有的具体单例、不可替换，正落 `.Instance` 语义），经
`FrameworkComponent<T>` 基类在构造时登记。用途：让"模块内兄弟类取本模块 Manager"从
`GameEntry.<自己模块>`（依赖 Core 门面）改为 `<Manager>.Instance`（同模块内），
消除 ADR-002 3a 点名的伪耦合——这是未来沿 DAG 切 asmdef 的强制前置。见该实施记录。

### ADR-003 实施记录：Manager `.Instance` 访问器 + 同模块自引用去门面（2026-07-09）

**状态**：已实施（低成本前置切片；跨模块门面互调的全量 DI 化仍属挂起的 3b）。

**机制**：Kernel 新增 CRTP 基类 `FrameworkComponent<T> : FrameworkComponent`
（`where T : FrameworkComponent<T>`），构造时登记 `public static T Instance`。组合根
`GameEntry` 经 `new T()` 造 Manager 时即登记，早于 `OnInit`；`GameEntry.X` 门面属性与
`X.Instance` 指向同一对象。

**转换范围（仅同模块自引用——兄弟类只为取本模块 Manager 而绕 Core.GameEntry）**：
4 个 Manager 改继承 `FrameworkComponent<T>`（Resource / Stage / Input / Scene），
其模块内 6 处调用改直取：

| 文件 | 原 | 现 |
|---|---|---|
| `Resource/GameObjectPool` | `GameEntry.Resource` | `ResourceManager.Instance` |
| `Resource/AddressableGameObjectProvider` | `GameEntry.Resource` | `ResourceManager.Instance` |
| `Stage/GameStageNavigationManager` | `GameEntry.StageManager` | `GameStageManager.Instance` |
| `Input/InputBlockScope` | `GameEntry.Input` | `InputManager.Instance` |
| `Scene/SceneBase`（2 处代码，doc 示例保留） | `GameEntry.Scene` | `SceneManager.Instance` |

**收益**：这四个模块的目录内代码不再为「取自己的 Manager」依赖 `Core.GameEntry`——拆 asmdef
时这正是会成环的那类边（模块→Core→模块）。保留的 `GameEntry.X` 只剩两类：对外公共 API、
真实跨模块边（如 `GameStageManager`→`GameEntry.Scene`，属 DAG 的边，留到 3b）。

**未动**：跨模块门面互调（Tips→Network、Audio/UI→Resource 等）——它们是真依赖，
换 `.Instance` 只是把「经 Core 取」变「直取」，属 3b 全量 DI 的工作量，本切片不含。

**验证**：Kernel/Framework/Tests dotnet build 全绿；自跑 run-ci EditMode + 资源门禁通过。

**补充（全量统一，2026-07-09）**：上一切片只转了有同模块自引用的 4 个 Manager，留下
「部分 Manager 有 `.Instance`、部分没有」的不一致 API 面（违反最小惊讶）。经复议：`.Instance`
是**访问约定**而非投机功能，约定应统一——遂把全部 **17 个** `FrameworkComponent` 派生 Manager
一律改继承 `FrameworkComponent<T>`（每个仅基类声明改一行、CRTP 零行为改动）。此后
「Manager 是否有 `.Instance`」可预测（都有）；`GameEntry.X` 继续作为对外业务门面，`.Instance`
为框架内部访问——边界靠 ADR-003 约定（`internal` 跨 Kernel→Framework 程序集不可行，故保持
`public`）。业务侧访问路径不变。（此处「internal 不可行」仅就 Kernel→Framework 跨程序集的
`.Instance` 访问而言，勿据此推断「internal 收口整体不可行」——边界硬化的完整讨论见下方
「ADR-003 补遗」。）

### ADR-003 补遗：边界硬化的正确杠杆是「包边改可见性」而非「拆 asmdef」（2026-07-09）

**背景与纠错**：先前记录（本 ADR 与 ADR-002）把「阻止消费方绕过门面直取
`NetworkManager.Instance`」的收口手段表述为「留到 3b 独立 asmdef 启用 `internal`」。
**这个成本估算是错的，特此纠正**：对一个以 UPM 包分发的框架，要守的边界**本就已经是程序集
边界**（`com.frameworkbase.*` 各编译成独立程序集）。因此收口**无需拆每个 Manager 成独立
asmdef**，只需在包这一层决定哪些类型 `public`。

**要防的耦合腐烂分两类，别混为一谈**：

1. **跨层反向依赖**（Foundation→Framework）——已由三层 asmdef DAG 编译期挡死（ADR-002）。最重要的一条，已到位。
2. **消费方绕过门面直取具体单例**——现仅靠「门面 + 约定」，编译器不管。本补遗针对这条。

**正确的收口路径（成本远低于拆 asmdef）**：

- `public` = 对所有消费方的**长期契约**（要管版本）；把 `GameEntry` 门面 + `INetworkService`
  等接口留 `public`，把 `NetworkManager` 这类具体实现改 `internal`——一刀对**包外**（游戏/热更
  程序集）消失，对**包内**（CRTP 的 `.Instance`、同门面）无损。仅在**同一** asmdef 内改可见性**即可**，非拆模块。
- `GameEntry.X return NetworkManager.Instance` 成立的前提是二者同程序集——它们本就同在 `core`
  包，故天然成立，无需引 DI；真正被挡住的只有**包外**代码。
- 测试程序集用 `[assembly: InternalsVisibleTo("Framework.Tests")]` 开定向后门，不影响测试。

**为何值得做（服务「公开面小而稳」这一健壮性支撑）**：大厂框架的健壮性核心不是某个关键字，
而是「对外只暴露接口/门面，具体实现自由重构而不破坏消费方」。把 Manager 从 `public` 收成
`internal` 是这条路的自然延伸，给未来重构 Manager 内部的自由。这与 .NET 生态（Roslyn /
ASP.NET Core / .NET runtime 及 Unity 引擎自身 C# 层）普遍的 `internal` +
`InternalsVisibleTo` 实践一致。

**为何分两步、别今天全改**：改 `internal` 是一次 **breaking change**——任何已直取具体
`Manager` 的消费方代码会编译失败。故：
- **新模块即刻遵循**：实现 `internal` / 只暴露接口 + 门面，不欠新债。
- **存量 Manager 收口**排进一次**带主版本号**的边界整理，给消费方迁移窗口，勿贸然打断当前 P1。

**更稳的过渡选项**：若想要 CI 约束又暂不动可见性，加一条**架构单元测试**（反射扫程序集引用，
断言「业务命名空间不得引用 `*Manager` 具体类型」，违反即 CI 挂红）。零 breaking、可逆；局限是
只对**同仓能编到**的代码有效，独立分发出去的消费工程测不到——那一种仍需 `internal`。

**结论修订**：删去「必须等 3b 拆 asmdef 才能收口边界」的旧表述。收口 = **包内改可见性 +
分两步迁移 + 架构测试兜底**，与是否拆 asmdef（3b/3c）无关，另有其自身 ROI 权衡，见
ADR-001/002。

### ADR-003 补遗：静态门面冻结——`GameEntry.*` 静态访问点不再新增（2026-07-24）

**背景**：一次大厂级评审复核指出，`GameEntry` 上已有 40+ 个 `public static ... { get; private set; }`
Manager 访问点，构成 Service Locator + 全局可变单例。这是知情负债（本 ADR 已权衡：便利 vs 隐式耦合、
不可并行测试），**问题不在存量，而在增量**——ADR-008 修订「第 13 点」已就 `UITargetRegistry`
批评过"往既有门面上堆"，此处把它上升为可执行红线，避免每加一个能力就顺手挂一个静态字段、
让全局面无声膨胀。

**决策（红线，评审 checklist 项）**：
1. **冻结**：`GameEntry` 的静态 Manager 访问点视为已封口清单，**默认不新增**。新增框架能力优先走
   ①构造/方法注入，②中间层模块 `RegisterCapabilities` 通道（ADR-008），③既有 Manager 的实例成员——
   而非再开一个 `GameEntry.Xxx` 静态门面。
2. **例外**：确需进程级唯一访问点时，在本 ADR 追加一行说明理由（谁依赖、为何不能注入），评审据此把关；
   写不出理由的新静态门面通不过评审，与 banned-api 豁免同一设计意图。
3. **不推翻存量**：既有 40+ 访问点重构成注入的边际收益低、成本高，**刻意保留**；本条只管增量方向。

**放弃了什么**：没有引入 DI 容器（Zenject/VContainer）。容器能根治全局态，但会改写整个装配根、
与 HybridCLR 反射/裁剪的兼容需专门验证，ROI 不支持为"更干净的接线"付这个代价——`ManagerManifest`
的显式清单 + 拓扑测试已覆盖初始化时序这一最实际的痛点。

## ADR-004：网络协议契约下沉 `Framework.Protocol.Abstractions`（2026-07-12）

**状态**：已实施。新增程序集 `Framework.Protocol.Abstractions`（asmdef 落 `Protocol/`）。

**背景**：`INetMessage / IResponse / IRequest<T>` 三个网络消息契约接口原在 `Framework`
运行时程序集内（`Network/INetMessage.cs`）。热更协议程序集 `GameProtocol` 仅为实现这三个
marker 接口，却引用了**整个** `Framework`——而 `Framework` 拖着 `Unity.Addressables /
HybridCLR.Runtime / Unity.TextMeshPro` 等重型依赖。`GameProtocol` 本身在
`HybridCLRSettings.hotUpdateAssemblies` 中（热更程序集），等于把重型 AOT 依赖拽进了热更
协议拓扑，且服务端无法复用纯协议程序集。

**决策**：把三个契约接口从 `Framework` 抽到独立薄程序集 `Framework.Protocol.Abstractions`：
- 仅依赖 `Google.Protobuf`（`isExplicitlyReferenced: 0`，自动引用）；`noEngineReferences: true`
  ——**引擎无关**，服务端可原样复用协议契约。
- **命名空间保持 `Framework.Network` 不变**（命名空间 ≠ 程序集名），故 `GameProtocol` 与
  `Framework` 内 `Network/*` 消费方**零源码改动**，只改 asmdef 引用。

**依赖重连**：
- `Framework` → 新增引用 `Framework.Protocol.Abstractions`（NetworkManager 等仍在 `Framework`，
  运行时逻辑不动）。
- `GameProtocol` 引用由 `["Framework"]` 收敛为 `["Framework.Protocol.Abstractions"]`，
  彻底脱离重型 Framework。
- `HotUpdate`（入口约定参考实现，将经 `GameProtocol` 消息发网络请求）补引契约程序集，
  使 `NetworkManager.RequestAsync<T>(IRequest<T>)` 可见。

新依赖图仍为无环 DAG（`Protocol.Abstractions` 为 sink）：
`Framework/GameProtocol/HotUpdate → Protocol.Abstractions`；`Framework.Network` 运行时
`→ Protocol.Abstractions`。

**入口名/入口类型可配置（已落地）**：此前入口程序集名 `HotUpdate` 与入口类型
`HotUpdate.Entry.HotfixEntry` 硬编码在 `VersionManager` / `HotUpdateManager.StartHotfix`，而热更
**清单**已可经 `AppConfig.HotUpdateAssemblyFiles` 配置——两者不一致。现补齐：新增
`AppConfig.HotUpdateEntryAssembly` / `HotUpdateEntryTypeFullName`，`VersionManager.EntryHotUpdateAssemblyName`
由 `static readonly` 改为配置优先属性，并新增 `HotUpdateEntryTypeFullName` 属性；`StartHotfix` 反射改读该属性。
**默认值不变**（回退 `HotUpdate` / `HotUpdate.Entry.HotfixEntry`），既有项目零迁移。一致性双保险：门禁 R4
静态校验「有效入口 ∈ 热更清单」（配置优先，回退单行解析 `DefaultCodePatchFileName`）；`VersionManagerTests`
用编译真相锁死「入口 ∈ 清单 + 入口类型为含命名空间全名 + 默认值即历史约定」。

**已落地的 asmdef 依赖门禁**：`Tools/ci/check-asmdef-deps.ps1`（纯静态、不需 Unity/License，
秒级）把本 ADR 与 ADR-001/002 的约束焊成 CI 强约束——R1 无环、R2 分层单向且核心层不引测试/热更/
业务、R3 被依赖的热更协议程序集不得引重型 `Framework`、R4 热更清单三方一致、R5 测试程序集
`autoReferenced=false`。已接入 `ci.yml`（`asmdef-gate` job，`tests` 前置）与本机 `run-ci.ps1`。

## ADR-005：可信多 CDN 回退的安全边界——Host 不是内容身份（2026-07-14）

**状态**：已实施。新增 `HotUpdate/TrustedCdn.cs`（`TrustedContentIdentity` / `TrustedCdnRouteSet` /
`CdnHealthTracker` / `TrustedCdnDownloadClient`），`AppConfig.UpdateCdnEndpoints` 配置项，运行时/构建
门禁共用校验 `UpdateSecurity.ValidateCdnEndpointConfiguration`；`TrustedCdnTests` 253 行锁定不变量。
配套的同批运行时安全硬化（磁盘失败关闭、缓存治理、网络生命周期恢复）不变量一并记于文末，避免只活在
代码注释里。

**背景**：单一 CDN 一旦局部故障（某边缘节点挂、某地区被墙、证书临时失效），热更整链路即中断，玩家卡在
更新页。直觉解法是「配一串备用域名，轮着下」——但热更下载的是**将被加载执行的远程代码**，把「多域名
回退」做成朴素的 URL 列表会打开两个致命缺口：

1. **Host 混入信任判定**：若某个 Host 被劫持或错配，它返回的字节只要「能下下来」就被拼进安装流程。
2. **跨 Host 断点续传**：A 下一半、B 续另一半，拼出来的根本不是任何一个已签名对象——完整性校验形同虚设。

而备用 Host 若来自 RemoteConfig 等**未签名**下发通道，等于给攻击者一个「不改包、只改配置」就能把代码
下载重定向到任意站点的开关。

**决策**：回退只作用于**传输层**，信任判定完全独立于 Host。

- **内容身份四元组**（`TrustedContentIdentity`）= `ManifestId(Guid)` + 相对路径 + `Size` + `SHA-256`。
  **Host 不属于身份**：不同 CDN 只有在四个字段完全一致时才被允许承载同一个对象；校验发生在下载完成
  **之后**，任一 Host 的产物都要过同一把签名/哈希尺子。
- **端点随包体构建，禁止远程下发**：`UpdateCdnEndpoints`（`UpdateCdnEndpointDefinition[]`）是 `AppConfig`
  字段，Host 变更必须走客户端构建 → 安全门禁 → 应用发布。注释与 Tooltip 均显式声明「不得由未签名
  RemoteConfig 覆盖 Host」。
- **构建期即拒绝不合规拓扑**（`TrustedCdnRouteSet.TryCreate`，运行时与 `HotUpdateSecurityBuildCheck`
  共用）：端点总数 ≤ 8；名称唯一且合法；`AppEnv` 必须与主环境**逐字符一致**（禁止 prod/qa 交叉回退）；
  每个端点必须是**独立传输 Origin**（scheme + IdnHost + port 三元组去重，否则不构成独立故障域）；渠道根
  必须含**独立环境路径段**、HTTP(S)、禁止 UserInfo/Query/Fragment/非规范化转义。
- **相对路径是回退的唯一输入**（`IsSafeRelativePath`）：调用方运行时不能传入新 Host；路径拒绝 `..`、
  绝对路径、反斜杠、`? # %`、越界字符集与超长段——杜绝目录穿越与 Host 走私。
- **跨 Host 不复用部分文件**：每次换 Host 前删除 `savePath` 与 `.download`，`forceRefresh:true` 全量重下；
  在没有 ETag/长度不可变性证明时绝不拼接不同对象。
- **按失败类型分级熔断**（`CdnHealthTracker`，进程内、按 Origin）：传输失败累计阈值 2 → 隔离 30s；
  **完整性失败隔离更久**（5min），因为它更可能是投毒/错配而非抖动；命中安全类失败（本地信任根缺失等）
  与 Host 无关，**立即 break 失败关闭**，继续回退也不可能恢复。

**同批运行时安全硬化不变量**（各自有实现+测试，此处只沉淀「为什么」）：

- **磁盘失败关闭**（`Storage/StorageCapacity.cs`）：预算 = Payload + 固定开销(4MiB) + max(最低保留 64MiB,
  Payload×10%)；卷空间查询失败显式返回 `Unknown`，`StoragePreflight.CanProceed` **仅** `Sufficient` 为真——
  查询失败**绝不**当作空间充足。在 `HotUpdateManager` 中于 `PrepareStagingSlot` **之前**门禁。
- **缓存治理保护事务槽**（`Storage/CacheCleanup.cs`）：Active/Pending/LKG/提交中槽 `IsProtected`，参与容量
  统计但**永不进入删除计划**；高(0.90)/低(0.70)水位与磁盘缺口**双触发**；删除顺序确定（Kind →
  最旧写入 → 路径）；`StorageAdmission.Ensure` 在 `Unknown` 时不做破坏性清理，清理后**以真实卷重查**
  为准入事实，绝不相信「计划释放量」。
- **网络生命周期 Epoch 模型**（`Network/NetworkLifecycle.cs`）：单调时间记后台窗口，后台暂停心跳/计时/
  退避；短后台（≤`NetworkBackgroundGraceSeconds` 10s）回前台先探活（`NetworkForegroundProbeTimeoutSeconds`
  5s 超时视为半开 TCP），长后台或网络代际变化（LAN↔Carrier / Fingerprint 变化）**废弃旧 Epoch** 后串行
  重连+重鉴权；`SessionExpired` 为永久失败，停止拿过期令牌空转；离线队列仅接受显式 ReadOnly/服务端去重请求。

**运维接线见 `HotUpdate/HOTUPDATE_RELEASE_GUIDE.md`**（CDN 配置规则、磁盘/缓存错误码、排障表）。

## ADR-006：配表分片——以一致性域为原子单元的多库模型与三级文案取值（2026-07-16）

**状态**：已实施（首批两片：`main` = config.db + `language` = language.db；`ConfigShardCatalog`
声明片目录，`ConfigManager` 多片路由，导出管线按片落库，LaunchFlow 首个文案前提前就绪 language 片）。

**背景**：配表此前是单一 `config.db`（首包 `StreamingAssets/RefData/`、热更经 Addressables
`RefData/config.db`、运行时活动副本在 `persistentDataPath`）。两个结构性问题：

1. **膨胀**：所有表挤一个文件——改一行文案要下发整库；表规模增长后下载 churn、导出耗时、
   出厂基线体积同步恶化，且无法按 locale/模块做差量。
2. **language 表需要得最早、更新得最频繁，却搭最晚的车**：库在 LaunchFlow Step 6b 才安装
   （Android 的 StreamingAssets 是 `jar://`，SQLite 无法直开，必须先提取），首装 Step 1~5 的
   Loading 文案只能落到 `Language.GetOrDefault` 的源语言默认值（三级兜底的第三级成了常态路径）。

**讨论中否决的方案——运行时行级双库叠取**（取 key 时先查热更库、miss 再查随包库）：

- **版本倒挂陷阱**：整包更新后随包基线比热更库新，盲目 hot-first 会用旧热更文案盖新随包文案；
  行级判定无法承载"谁更新"的语义（行没有版本，只有库有）。
- **关系型混版**：技能表引效果表时行级叠取会造出"新技能行 + 旧效果行"这种无法审计的组合。
- **破坏既有事务边界**：内容发行事务（LKG 快照、`.bak`、统一启动确认点、出厂回退）全部是
  **文件粒度**；行级叠取使"当前生效内容"不再对应任何单一文件，回滚/审计失去锚点。
- 运行时双句柄、双查询路径的常驻复杂度。

**决策**：**片（shard）是版本、下载、回滚、覆盖的统一原子单元**。三级取值语义
（热更 → 随包 → 兜底）在**安装期**消解为"活动片文件"，运行时每片只开一个文件：

1. **片 = 一致性域**：互相引用的表必须同片；片内整体替换，片间独立版本。首批按"加载时机 +
   更新频率"切两片：`language`（启动最早需要、文案改动最频繁）与 `main`（其余全部，默认片）。
2. **片目录 `ConfigShardCatalog`**（ConfigData/，纯静态声明）：表名 → 片文件名的唯一映射源，
   运行时路由与导出管线共用，杜绝两侧漂移。片文件缺失时表路由**回退 main 片并告警**——
   老项目单库零迁移，导出配置错误可见不致崩。
3. **版本门控与完整性不新建机制**：每片沿用既有 per-db 门控（schema 兼容检查 + 随包基线更新
   检测 + resourceVersion 防倒挂），热更片的完整性/版本身份复用 Addressables catalog + 签名发布
   清单（`ResourcesOut/RefData/{片}.bytes` 经目录约定自动收编为地址 `RefData/{片}`）——
   **不引入第二套签名清单**。
4. **事务按片实例化、确认点统一**：每片一个 `ConfigDatabaseInstaller`（`.tmp/.bak` 状态机不变），
   `Confirm/Restore/HasUnconfirmedBackup/FactoryReset` 按片迭代；一轮热更中任一片安装失败即
   整轮失败并回滚本轮已装片——绝不出现"新 language + 旧 main"的跨片错配。
5. **language 片提前就绪**：LaunchFlow 在第一条 Loading 文案之前 `EnsureShardReadyAsync(language)`
   （小文件同步级提取，后续启动为存在性检查）。首装提取窗口从"整库安装完成"缩到近零；
   `GetOrDefault` 三级兜底从常态路径退化为异常保险（提取失败/库损坏），**保留不删**。
6. **导出侧按片路由**：`ExcelExporter` 逐 sheet 查片目录决定落库文件；孤儿表清理按片执行
   （表迁片后自动从旧片删除）；`.bytes` 热更产物按片同步。language 等框架 Bootstrap 表
   （生成类已预置于 `ConfigData/Bootstrap/`）跳过代码生成、只导数据，避免热更侧长出重复类。

**扩片前置条件（记录，未实施）**：新增业务片之前必须先落**跨片外键校验门禁**（DataValidator
禁止跨一致性域引用，或仅允许引用稳定片）；language 片后续可按 locale 再拆（首包只带默认+当前
语言）；`main` 拆 core/activity 的触发阈值为单片 >8~16MB 或热更 churn 集中于少数表；下载体积
若仍是痛点走 hdiff 二进制差分，**不做行级 delta 表**。

**后果**：首包多一个数据库文件与一次小文件提取；ensure/confirm/restore 由单路径变按片迭代。
换来：改文案只下发 language 片不动大库；首装第一条 Loading 文案即可本地化；后续扩片是改
片目录声明而非动架构。

## ADR-007：通用补间接入 PrimeTween——直接暴露而非包门面，作硬依赖不加 define（2026-07-16）

**状态**：已实施。新增 `Tween/`（`TweenBootstrap` 配置引导 + `TweenAsyncExtensions` UniTask/取消桥 +
`TWEEN_GUIDE.md`）；`Framework.asmdef` 加 `PrimeTween.Runtime` 程序集引用（PrimeTween 的运行时 asmdef 名为
`PrimeTween.Runtime`，命名空间才是 `PrimeTween`；无 `versionDefines`）；`UIAnimator` 重写为
直接基于 PrimeTween 的 Tween/Sequence；`GameEntry.Awake` 早于 Manager 初始化引导 `TweenBootstrap.Initialize()`。
PrimeTween 由工程 `manifest.json` 提供（npm scoped registry `com.kyrylokuzyk`），与 UniTask/HybridCLR 同
「壳工程供依赖」模型、同为**硬依赖**。

**背景**：主干缺通用补间——`UIAnimation`/`UIAnimator` 只有窗口开关的手写 `Time.deltaTime` 逐帧插值，
场景/相机/数值动画无统一方案。审计（对标 DOTween/PrimeTween/QFramework）将其列为 P1 体验缺口。选型定
PrimeTween：零运行期分配、结构体句柄、AOT/IL2CPP 安全、WebGL 可 await、销毁目标即安全终止。

**决策一：不把 `Tween`/`Sequence` 再包一层框架门面。** 与 Http/Serialization/Storage 那类「接口 + `.Shared`
可注入默认」（ADR-003）**刻意不同**——补间库的价值就是其零分配流式 API：包门面要么重造整个动画表面
（数百方法）、要么照样泄漏 `PrimeTween.*` 类型，还会因委托/装箱引入分配，净负价值。业界惯例即直接用。
故业务/热更程序集 `using PrimeTween;` 直调；框架只补三块它该管的：① 启动期容量+默认缓动配置
（`TweenBootstrap`，杜绝运行期扩容 GC）；② UniTask+`CancellationToken` 桥（`TweenAsyncExtensions`：取消
= `Stop` 停在当前值、不抛、await 正常返回，对齐框架既有动画语义）；③ UI 过渡预设复用（`UIAnimator`）。

**命名护栏**：框架根命名空间 `Framework` 内**禁止**出现名为 `Tween` 的类型——否则 `using Framework;` +
`using PrimeTween;` 触发 CS0104 二义（与 README 记的 `Logger` 同类坑）。新增类型一律 `Tween` 前缀
（`TweenBootstrap`/`TweenAsyncExtensions`），`Tween` 这个名字只属 `PrimeTween.Tween`。

**决策二：作硬依赖，不加 `FRAMEWORKBASE_PRIMETWEEN` 之类 define + 回退。** 补间既已被架构决策选定为
框架标准、且 UI 依赖它，它就是**核心标准**而非可选厂商件——应与 UniTask/HybridCLR 同等按硬依赖处理，
不留 `#if` 平行分支。曾试过用 `versionDefines` 把它做成「缺包即回退手写 lerp」的可选依赖，评估后**撤销**：

- **过度设计**：平白多出一条要长期维护 + 双测的代码路径，收益只是「引用框架却没配 scoped registry 的工程
  不报红」——而这类工程本就无法编译（UniTask/HybridCLR 同样缺），可选补间并不能救它。
- **与自身惯例不一致**：框架对 UniTask（全异步基座）就是无 `#if`、无回退的硬依赖；补间同属被选定的
  底座能力，没有理由特殊对待。
- **define 的正当场景是「可选厂商集成」**：本仓库 `FRAMEWORKBASE_BUGLY_SDK`（Bugly 崩溃后端，有则接、
  无则用本地后端）才是 define 的正确用法——那是真可选的厂商件；补间不是。

**为何不进 Foundation/Kernel 底层**：补间消费方（UI/Scene/Camera）全在 `Framework` 运行时层，且 PrimeTween
是 Unity 重依赖，下沉无收益；`Tween/` 落 `Framework` 程序集即可，无需新 asmdef（延续 ADR-001「不轻易拆」）。

**已知可调项**：UI 过渡默认跟随 `Time.timeScale`（`UIAnimator.UseUnscaledTime=false`，与历史逐字一致）；
游戏若在 `timeScale==0` 弹窗需置 true 防时停卡住。补间容量默认 200，按真机 `Max alive tweens` 调
`TweenBootstrap.Initialize(capacity)`。

**门禁影响**：asmdef 依赖门禁只校验工程自有程序集（外部包引用被 `Resolve-ProjectRefs` 过滤），`PrimeTween`
引用不触发 R1..R5。

## ADR-008：三层启动模型——框架能力 / 中间层自带业务 / 热更业务入口（2026-07-22）

**状态**：已决策，待实施（本条为方案定稿，迁移分步执行，见文末「实施路线」）。

**背景**：配置驱动引导框架落地后暴露了分层渗漏——具体表现为两处「放错层」，且组合根
`GameEntry` 从「能力宿主」退化成「什么都往里塞的服务定位器」：

1. **引导引擎（`Guide/`）住在 `Framework` 主程序集**，与 UI/网络等底层能力同层，而它其实是搭在
   编排原语之上的一个**具体应用**；
2. **红点系统被劈成四处**：核心逻辑（`RedDotService/Tree/Provider/Catalog`）在最底层的
   `Framework.Foundation` 程序集，账号同步/导航在 `Framework`，徽标 UI 在 `Framework/UI`，编译器在
   `Framework.Editor`；
3. `GameEntry.Awake` 亲手 `new GuideRunner(...)`、`new GuidePresentationService(...)`、注册引导内置
   编排、订阅 `GuideCompleted/…` 清遮罩，并持有 `RedDots/Guides/GuidePresentation` 静态字段——
   这与它自己代码注释写的「框架只创建空服务，不持有业务拓扑」自相矛盾。

根因是缺一个明确的**中间层**：一批「框架自带、开箱即用、但属于业务而非底层能力」的小系统
（红点、引导，未来可能有签到/公告等）无处安放，只能挤进底层或组合根。

**决策**：确立三层启动模型，层间依赖单向、由 asmdef 编译期强制。

```
L3  热更业务入口 (HotUpdate / Clicker 示例)
        │  维护模块清单：host.Use(new RedDotModule()).Use(new GuideModule())
        ▼
L2  中间层「框架自带业务模块」  Framework.Modules（单一 asmdef）
        │  RedDot/ + Guide/，各模块实现 IFrameworkModule
        ▼
L1  框架能力  Framework（主）→ Framework.Foundation（编排原语等）→ Framework.Kernel
        │  提供 UI / UiTargets / 编排服务 / 通用遮罩件 / 模块宿主 + IFrameworkModule 契约
        └─ L1 不引用 Framework.Modules（编译期锁死铁律）
```

**要点与理由（按权重）**：

1. **依赖分层由 asmdef 边界强制；模块无需为此独立成 UPM 包**（延续 ADR-001/002/004）。asmdef 与 UPM 包
   是正交的两个维度——asmdef 管编译期依赖方向，UPM 包管分发单元，一个包内可容纳多个 asmdef，二者不是
   替代关系。红点/引导是随框架同节奏演进的自家小系统，不是 Bugly 那种需独立版本/发布的第三方件，为它们
   单独开 UPM 包（`package.json`/版本/依赖声明/发布流程）是过度设计。故在 `core` 包内新增 asmdef 承载
   中间层，用 asmdef 引用方向做编译期强制，分发仍随 `core` 包一体。

2. **中间层用单一 asmdef `Framework.Modules`**（Editor 侧对称建 `Framework.Modules.Editor`，把现在混在
   `Framework.Editor` 的红点/引导编译器归位）。刻意**不**给每个模块一个 asmdef——对当前仅两个自家小
   系统而言，per-module asmdef 与独立包同属过度工程。放弃的两点如实记录：
   - **模块间编译期隔离**：红点与引导本应正交，单 asmdef 下「引导不引用红点」只剩自觉，编译器不拦；
   - **asmdef 级物理可选**：不能只裁红点留引导（要裁一起裁）；但**运行时可选**（L3 不 `Use` 即不启动）
     仍逐模块可控，实际影响小。
   低成本补偿：目录 + 命名空间即边界（`Modules/RedDot/`、`Modules/Guide/`，命名空间保持
   `Framework.RedDot` / `Framework.Guide`）；红线——中间层内**模块之间默认不互相直接类引用**，
   真需协作走 L1 的编排/事件做中介；可选加一条架构单元测试断言模块命名空间互不引用。

3. **红点迁出 Foundation**（回答「红点放 Foundation 是否合适」：不合适）。分层判据是**概念职责**，
   不是「能不能编译进去」。红点核心逻辑碰巧无 Unity 依赖所以**能**塞进 Foundation，但 Foundation 的
   定位是「任何项目、任何系统都可能复用的中立基础设施」（序列化/HTTP/存储/**编排原语**/纯数据结构）；
   红点是有明确业务语义的系统（DAG 聚合 + 账号已看版本 + 服务端同步 + 徽标 UI），是「搭在基础设施上的
   通用业务」，属 L2。其「红点树」只服务红点、无第二消费者，所谓通用数据结构是伪通用，随模块一并迁出、
   不为其单独保留 Foundation 席位。**编排原语（`Foundation/Orchestration`）相反，留 Foundation/L1**——
   它是真中立原语（All/Any/Not 组合、触发绑定、动作执行），无业务概念，符合 Foundation 定位。

4. **引导表现能力从 L1 下沉 L2**（一处必须顺手修正的错放）：`UIOrchestrationBuiltins` 里的
   `GuideFocusTarget` / `GuideClearFocus` 两个 Action 及 `GuidePresentationService` 只为引导存在，却注册在
   L1 的 UI 编排内置里。它们归 `GuideModule` 在注册阶段自行注册。L1 的 UI 编排内置**只留中立能力**：
   窗口开关/生命周期、Target 点击、Delay、开关窗口。挖孔遮罩组件 `GuideMaskOverlay` 作为通用 UI 表现件
   可留 L1，建议改名去掉引导语义（如 `MaskHoleOverlay`），Focus/Clear 的编排封装随引导模块走。

5. **编排统一在 L1，两阶段启动**。厘清两种 catalog：**编排 catalog（Rule/Trigger/Action）= 全局共享
   配置**，由 L1 编排服务持有、被引导/业务共同消费；**GuideCatalog = 引导模块私有**。宿主两阶段：
   - **Phase 1 RegisterCapabilities**：各模块把 Evaluator/Binder/Executor 注册进 L1 编排服务（引导在此
     注册 GuideFocus/Clear；业务注册领域规则）——此阶段不得依赖别的模块已就绪；
   - **Freeze**：宿主冻结并 `Initialize` 编排 catalog，此后只读。编排 catalog 的**数据构建**仍由热更侧
     构建器提供（它认识 config 表），L1 只管「何时冻结、冻结后只读」；
   - **Phase 2 StartAsync**：各模块 new 运行器、`Initialize` 自己的私有 catalog、接线、开始监听。
   现有 `GuideBootstrap.Install` 里「一次性 Register + Initialize」即此两阶段的雏形，改造是把散装
   Install 收敛成宿主驱动的两阶段。

6. **`IFrameworkModule` 契约在 L1，实现在 L2，L3 组装**（依赖倒置，方向不破）。契约保持最小：
   `RegisterCapabilities()` / `StartAsync()` / `Dispose()`（+ 可选 `OnLowMemory()`）。宿主生命周期由
   `GameEntry`(L1) 驱动（持有 `List<IFrameworkModule>`、跑两阶段、逆序 Dispose、广播低内存）。模块清单由
   **L3 维护**（Clicker 的 `RuntimeCatalogBootstrap` 作示例），可选性 = 列不列进清单。

7. **启动锚点**：L1 能力在 `GameEntry.Awake` 就绪（含空的编排服务）；**L2 模块两阶段跑在「配置库就绪
   之后」**（现 `OnBeforeBusinessEntry` / `RuntimeCatalogBootstrap.Install` 时机），因为编排/引导 catalog
   内容来自热更 `config.db`。此时序与现状吻合。

8. **账号级/帧级生命周期作为模块契约的可选阶段，由宿主有序驱动**（本条修订自初稿的“账号走事件”）。
   实施红点时发现事件模型不成立：红点已看版本必须在业务入口**之前有序 await 加载**（否则“先亮后灭”，
   这是既定设计目标），且需**逐帧** `FlushPending` 结算——fire-and-forget 的 event 既无法表达“等我加载
   完再进业务”的有序 await，也无法逐帧驱动。故 `IFrameworkModule` 增加三个**可选**钩子：
   `OnAccountEnterAsync`（宿主在业务入口前有序 await）、`OnAccountExit`（身份清除前同步收尾）、
   `OnLateUpdate`（每帧结算）；`FrameworkModuleBase` 提供空实现，引导模块不覆盖、零影响；`RedDotModule`
   在这些钩子里做账号会话 Begin/End 与帧末结算。`GameEntry` 只驱动宿主、不认识具体模块，依赖方向不破。
   引导那类纯事件驱动、一次性启动的模块用不到这些钩子——它们是为红点这类有状态、账号感知的模块准备的。

9. **访问点归模块自身**。模块自带静态入口（`Guide.Runner` / `RedDot.Service`，由各 Module 启动时赋值）；
   `GameEntry` 保留**能力**入口（`UI/Rules/Triggers/Actions/UiTargets`），移除**模块**字段
   （`Guides/RedDots/GuidePresentation`）。

**重拆触发条件（本决策的已知演进点）**：**出现第一例「中间层内模块间直接依赖」争议时**，重开讨论是否
按模块拆分 `Framework.Modules` 为独立 asmdef。在此之前维持单一中间层 asmdef，不预先拆。

**后果与迁移注意**：

- **移除 `GameEntry.RedDots/Guides/GuidePresentation` 是 breaking change**（调用点改走
  `RedDot.Service` / `Guide.Runner`）。因框架处于 `0.x` 孵化期（无外部消费方、`CHANGELOG` 已明示 API 可能
  调整），**本次迁移直接断掉旧入口、一次到位、不留过渡兼容层**：同批改完所有调用点，`CHANGELOG` 标注
  breaking。顺势把具体 Manager/Runner 实现收 `internal`、对外只留门面 + 接口（ADR-003 补遗方向），
  同属这次边界整理。
- **红点从 `Framework.Foundation` 迁出是本次改动面最大处**——牵动一批 `using`/命名空间与 asmdef 引用；
  迁出后 Foundation 回归「纯基础设施」（编排原语/存储/序列化…），层次更干净。
- **MonoBehaviour 换程序集务必连 `.cs.meta` 一起 `git mv`**：Unity 靠 meta 的 GUID 定位 MonoScript，
  保住 meta 则挂了 `RedDotBadge`/`UITargetAnchor` 的 Prefab/场景引用不断；漏带 meta 会整批掉引用。
- **asmdef 依赖门禁扩规则**（`Tools/ci/check-asmdef-deps.ps1`，见 ADR-004）：新增「L1 不得引用
  `Framework.Modules`」的 R6，把本 ADR 的铁律焊进 CI。

**实施路线（待执行，每步独立提交 + 全量门禁，可回退）**：

1. L1 落**模块宿主 + `IFrameworkModule` + 两阶段**骨架（先不迁任何模块，空跑通过）；
2. 建 `Framework.Modules` asmdef，**迁引导**进 `Modules/Guide/`：`GuideRunner/Catalog/ProgressStore` +
   下沉 `GuidePresentation` 与 `GuideFocus/Clear` Action，`GuideModule` 实现契约、暴露 `Guide.Runner`；
3. **迁红点**进 `Modules/RedDot/`：核心逻辑从 Foundation 迁出，账号接线搬进 `RedDotModule`，暴露
   `RedDot.Service`；
4. **清 `GameEntry`**：移除模块字段与接线，只留能力入口 + 模块宿主驱动；L3 `RuntimeCatalogBootstrap`
   改为维护模块清单；
5. Editor 侧归位（`Framework.Modules.Editor`）+ asmdef 门禁加 R6 + 可选架构单元测试（模块命名空间互不
   引用）。

### ADR-008 实施记录（2026-07-22）

**状态**：已实施（步骤 1–5 全部落地，逐步过 CI：编译 + EditMode + asmdef 门禁 R1–R6 + 资源门禁）。

**运行时三层落地**：`Framework`(L1) 引入模块宿主 `FrameworkModuleHost` + 契约 `IFrameworkModule`（两阶段
`RegisterCapabilities`→冻结编排→`StartAsync`，外加可选 `OnAccountEnterAsync`/`OnAccountExit`/`OnLateUpdate`）。
引导收敛为 `GuideModule`、红点收敛为 `RedDotModule`（均迁入 `Framework.Modules` asmdef，命名空间不变），
访问点改为 `Guides.Runner` / `RedDots.Service`。`GameEntry` 移除 `Guides/RedDots/GuidePresentation` 字段，
只保留能力入口 + 宿主驱动，不再认识任何具体模块。R6 门禁把"L1 不引用 `Framework.Modules*`"焊进 CI。

**Editor 侧的形态抉择（回答"中间层复杂起来 Editor 会不会有问题"）**：`ConfigPipeline`（导出聚合器）与
`CiGate`（门禁聚合器）天然要"认识各模块的编译器/校验器"，这是经典的聚合器/插件问题，有三种形态：

- **形态 A**：模块 Editor 工具全塞一个 asmdef、聚合器同程序集内直接调。无环但聚合器每加模块要改、分层不纯。
- **形态 B（陷阱）**：模块 Editor 各自 asmdef + 聚合器静态引用 → `Framework.Editor` ↔ 模块 Editor **成环**。
- **形态 C（本次采用）**：**依赖倒置 + 发现**。契约 `IConfigArtifactExporter`/`IBuildValidator` 放
  `Framework.Editor`；模块 Editor 工具实现契约并迁入 `Framework.Modules.Editor`（单向依赖 `Framework.Editor`
  的契约/`ExcelReader`）；聚合器用 `UnityEditor.TypeCache` 发现全部实现遍历执行，**不静态引用任何具体编译器**。
  依赖方向 `Framework.Modules.Editor → Framework.Editor` 单向、无环；`Framework.Editor` 不再引用
  `Framework.Modules`。

**为何直接上形态 C 而非留触发条件**：中间层业务若持续变复杂，形态 A 的"聚合器扇出 + 一旦独立 asmdef 就成环"
迟早爆发；形态 C 用 `TypeCache`（编译期建索引、无运行时反射开销）一次性把聚合器与模块解耦——**新增带配置/
门禁的模块，只要实现契约即被自动纳入导出与门禁，聚合器零改动**。这与运行时侧"宿主 + `IFrameworkModule` 注册
驱动"完全对称：两侧都是"契约 + 发现/注册"，心智负担最低。`TypeCache` 发现是 Unity 及大厂 Editor 扩展做插件
发现的标准手段（等价物：MSBuild task 发现、Roslyn source generator、DI 程序集扫描注册）。

**布局最终态**：
```
Framework.Kernel / Framework.Foundation / Framework(L1 能力：UI(含 Targets)/宿主/通用遮罩件/编排原语)
Framework.Modules(L2：Guide/ + RedDot/)          Framework.Modules.Editor(L2 Editor：Guide/ + RedDot/ 编译器与窗口)
Framework.Editor(L1 Editor：ExcelTool/CiGate/ConfigPipeline/契约/UIWindow 编译器)
L3 HotUpdate：OrchestrationBootstrap 冻结全局编排；RuntimeCatalogBootstrap 经 Modules.Use 登记各模块
```

### ADR-008 修订：架构复审后的六项收口（2026-07-22）

首轮落地后做了一次分层复审，暴露出"边界立住了但归属没划干净"的若干处，逐项收口：

**第 9 点 · 模块宿主的异常策略分两段**。原实现把 Phase 1/2 的异常与运行期回调一样吞掉，后果有二：
模块半装配后继续接收账号/帧回调；且真正根因会被随后的编排冻结伪装成"TypeId 未注册 Executor"这类
二级错误。现定为——**启动阶段 fail-fast**（标记模块 `Faulted` 后原样抛出，让登录失败在根因处），
**运行阶段隔离**（低内存/账号/帧回调单模块异常不影响其它模块）；`Faulted` 模块不再接收任何后续回调，
惟 `Dispose` 例外（可能已持有待释放资源）。

**第 10 点 · 全局编排装配独立于任何模块**。Rule/Trigger/Action 三个目录是全框架共享基础设施，原先
寄生在 `GuideBootstrap` 并以 `GameEntry.OnFreezeOrchestration = ...` 单槽赋值持有钩子——第二个需要
Payload 工厂的模块出现即静默覆盖。现拆出 L3 的 `OrchestrationBootstrap` 独占钩子，对外开放
`Register{Rule,Trigger,Action}PayloadFactory`；工厂以"构建器"形式登记、冻结时才求值，索引因而建在
配置库确定就绪的时刻。这补上了运行时侧长期缺失的、与 Editor 侧形态 C 对称的那一半：**模块既能自注册
Executor，也能自带 Payload 工厂，新增模块只改自己的 Bootstrap**。

**第 11 点 · 编排 TypeId 号段规约**。R6 门禁拦得住程序集引用方向，拦不住"L1 号段表里出现业务概念"
（`GuideFocusTarget` 曾定义在 L1 的 `BuiltinOrchestrationTypeIds` 里）。现与协议主号、广播枚举同构地
划段：Rule 千位 1 / Trigger 千位 2 / Action 千位 3，每类内 **x001-x099 L1 框架段**（只放 UI/时间等中立
能力）、**x100-x199 L2 模块段**（各模块在自己的程序集内定义）、**x200 起 L3 项目段**。引导的 3004/3005
是规约建立前的历史占位，归属已迁至 `GuideOrchestrationTypeIds`，数值待下次重导 `config.db` 时迁段。

**第 12 点 · 访问点发布是生命周期动作，不是构造副作用**。`RedDotModule` 原在构造函数里写
`RedDots.Service`，new 第二个实例即静默顶掉当前实例，测试之间也会串状态。发布改到 Phase 1
`RegisterCapabilities`——仍早于业务入口，UI 徽标可在目录初始化前先订阅。各模块 `Dispose` 一律以
`ReferenceEquals` 守卫后再清访问点。

**第 13 点 · Target 目录归 UIManager**。`UITargetRegistry` 是纯 UI 概念、生命周期与 UI 一致，挂在
`GameEntry` 上只是让静态门面继续膨胀（ADR-003 "不新增门面"的另一面是也别往既有门面上堆）。改为
`UIManager.Targets`。

**第 14 点 · 测试程序集按层拆分**。核心测试集原先直接引用 `Framework.Modules*`，L1/L2 测试混在一起；
模块只会越来越多，一个模块的测试编译失败会拖垮整个核心测试集。引导/红点测试迁入
`Framework.Modules.Tests.EditMode`，并把"核心测试集不得引用中间层"一并加进 R6 门禁。

**放弃了什么**：没有为运行时侧引入类似 `TypeCache` 的自动发现（HybridCLR 下跨程序集反射扫描有归属坑，
且 ADR-008 本就要求 L3 显式维护模块清单）——运行时保持"显式登记"，只把登记点从"别人的文件"改到
"自己的 Bootstrap"。号段也没有借这次改动强行迁移，避免在 Unity 占锁、无法重导 `config.db` 时动配表。

### ADR-008 补遗：引导表现改为可替换缝 `IGuidePresenter`（2026-07-25）

**状态**：已决策，随即实施（本补遗只立**代码侧的缝**；配表侧的模式/形状字段留到能重导 `config.db` 时另做）。

**背景**：ADR-008 第 4 点已把引导表现（`GuidePresentationService` + `GuideFocus/Clear` Action）下沉 L2，
但落地是**具象直连**——`GuideModule` 里 `GuideFocusTargetAction` 直接 `new ...(_presentation)` 攥着具体的
`GuidePresentationService`。而引导表现只有一种实现：四块 quad 的矩形挖孔遮罩。近期引导表现评审提出多种
高亮模式（原对象提层、视觉副本、Shader 圆角/羽化、世界物体高亮、非矩形形状）——其中矩形挖孔是框架该
自带的**最低成本基线**，其余是项目专属表现（L3）或将来的框架升级。具象直连没有替换点：想在 L3 换成
Shader 版或原对象提层，必须回头改 L2 的 `GuideModule`/Action，这与 ADR-008「框架主干不承载项目专属
业务表现、分层判据是概念职责」相抵。

**决策**：把引导表现抽成一条可替换的缝，框架只保证矩形基线。

1. **L2 定义接口 `IGuidePresenter`**（`Focus(targetId, scope, padding, dimAlpha)` / `Clear()` /
   `event Action DimClicked`），`GuidePresentationService` 作为**框架自带默认实现**（矩形挖孔基线）。接口与
   默认实现同住 `Modules/Guide/`——表现语义（挖孔、聚焦 Target）属引导业务，按第 4 点归 L2，不上 L1。
2. **`GuideModule` 依赖接口、按接口注入**：无参路径自建默认矩形实现（现状零行为变化），L3 可注入替换实现
   （Shader / 原对象提层 / 视觉副本）。方向 L3→L2 接口，依赖不破。
3. **缝的边界守死在「表现」**：presenter 只回答「把某 Target 表现成聚焦态 / 清除遮罩」，**不认识 Step/
   Runner**。步骤推进仍走 `CompleteTrigger`（表现层→Runner 零耦合），守住 ADR-008 第 5 点的编排/表现分离。
   `DimClicked` 已在前序缺陷修复（`30c80a4`）从 overlay 转发到服务级，接口把它纳入契约——替换实现也**必须**
   提供该事件（「点任意处继续」的 Trigger 将绑它，见 2-1 计划）。
4. **未知模式安全降级是 presenter 的契约义务**：将来 Focus payload 携带模式/形状提示（`HighlightMode` /
   `FocusShape`）时，由 presenter 解释；**内置矩形实现对不认识的模式一律降级为矩形并告警一次**，不得抛错。

**放弃了什么**：

- **不把多种 `HighlightMode` 内置进框架**。矩形之外的模式都不进 L2——框架只保证「矩形基线 + 缝」，避免
  框架主干承载项目表现（ADR-008 铁律）。多形状真要做，是挂在这条缝上的 Shader/SDF presenter，属 L3 或
  将来单独的框架升级。
- **不引入 presenter 注册表/自动发现**（按模式路由多个 presenter）。当前只有一个内置实现 + 可选一个 L3
  替换，单个注入点足够；真出现「同一引导按步切换多种 presenter」再议——延续「重拆触发条件」的克制。
- **不趁此加 `Shape`/`InputMode` 配表字段**。那要动 `Guide.xlsx` + 重导 `config.db`，在 Unity 占锁期不动
  配表（延续修订第 11 点的克制）。本补遗只立代码侧的缝,配表侧字段等导出窗口再落。

**后果与迁移**：

- 新增 public `IGuidePresenter` + `GuideModule` 构造签名微调 = 契约微调；框架处 `0.x` 孵化期，直接改、
  `CHANGELOG` 标注，不留兼容层。
- 顺 ADR-003 补遗方向：对外只留 `IGuidePresenter`，`GuidePresentationService` 可收 `internal`——L3 注入的是
  自己的实现、不需要 new 默认实现，默认实现由 `GuideModule` 无参路径自建。
- 纯代码改动，不碰配表/导出/分片；验证走一次 Unity 编译 + 现有引导 EditMode 用例（表现是 MonoBehaviour，
  覆不到，真机点验留给 PlayMode）。

## ADR-009：资源热更闭环——远程 Catalog 纳入已验签发布身份（2026-07-23）

**状态**：已决策，分步实施（本条为方案定稿；契约与校验先行，构建管线与客户端消费接线需真机发布演练验证，见文末「实施路线」）。

**背景**：代码热更（`CodeVersion` + `PatchFiles`）这条链是闭合的——`PatchFile` 的 `Size`/`SHA-256`
随 `UpdateInfo`（version.json）一并 RSA-SHA256 签名，客户端下载后逐文件对已验签摘要校验（见
`UpdateSecurity.ValidateCompleteCodePatchSet` / `FileVerifier`）。但**资源热更**（`ResourceVersion` +
Addressables 远程 Catalog）这条链实际是断的，核实到三处：

1. **远程 Catalog 根本没被构建**：`AddressableAssetSettings.asset` 的 `m_BuildRemoteCatalog: 0`，
   全仓 `grep` 无任何代码打开它；发布步骤 `HotUpdateReleaseSteps.BuildAddressables` 只临时覆盖
   `kRemoteBuildPath/kRemoteLoadPath` 再 `BuildPlayerContent`，**不建远程 catalog**。运行时
   `CatalogUpdateFlow` 调 `Addressables.CheckForCatalogUpdates` 永远查不到远程 catalog——资源热更空转。
2. **Catalog 不在签名身份内**：`UpdateInfo` 只签了 `ResourceVersion`（一个数字）与代码 `PatchFiles`，
   没有任何字段描述资源 Catalog 的内容身份。即便建了远程 catalog，其完整性也只由 Addressables 自带的
   **无签名 `.hash`** 保护——与热更"下载即将被加载的远程内容必须过签名尺子"（ADR-005）的安全基线不一致。
3. **客户端不消费发布台账**：`WriteReleaseLedger` 记了全产物 SHA-256，但客户端只信 Addressables 的
   catalog 机制，不核对台账。

**否决的方案——只靠 Addressables 自带 `.hash`（即"先通功能"档）**：把 `BuildRemoteCatalog` 打开、
让资源热更能跑，但 Catalog 完整性仍只由无签名 `.hash` 守。否决理由：`.hash` 是**变更检测**不是**真实性**
凭证，任何能改写 CDN 上 catalog+hash 的一方（边缘节点被劫持、对象存储配置错误、中间人）都能让客户端
接受并加载一个未经发布方签名的资源目录，进而把玩家指向任意 bundle。这正是 ADR-005 要堵的 Host≠内容身份
缺口在资源侧的翻版。资源 catalog 与代码补丁同属"将被加载执行/消费的远程内容"，必须同等对待。

**决策**：**远程 Catalog 的内容身份纳入已验签的 `UpdateInfo`，客户端消费前先对下载到的 catalog 字节
验签身份、失败关闭；发布管线负责构建远程 catalog 并把其真实身份写进清单。**

1. **契约扩展（签名自动覆盖）**：`UpdateInfo` 新增可选字段 `ResourceCatalog`（`ResourceCatalogFile`
   类型：`FileName` 安全叶子名 + `Size` + `SHA-256`）。因 `UpdateInfo` 整体 JSON 被 RSA 签名、且
   `ReleaseManifestWriter.ToJson` 是发布/客户端共用的唯一序列化入口（同类型同序列化器），加字段即两侧
   自动跟上、自动进签名覆盖，无需第二套签名清单——与 ADR-006「不引入第二套签名清单」一致。
2. **版本门控要求身份**：`UpdateSecurity.ValidateManifest` 增一条与代码侧对称的准入——`appCompare==0 &&
   server.ResourceVersion > local.ResourceVersion` 时**必须**携带通过 `ValidateResourceCatalogFile`
   的 `ResourceCatalog`；缺失或非法即拒绝清单（失败关闭）。`ResourceVersion` 未增长时该字段可空
   （老项目/纯代码更新零迁移）。
3. **客户端下载—验签—放行门**（Addressables 无"应用前验签"钩子，故加一道独立门）：资源下载前，
   客户端按 `RemoteLoadPath` + `ResourceCatalog.FileName` 自行拉取 catalog 字节，`FileVerifier` 对
   已验签 `Size`/`SHA-256` 校验；**仅当匹配**才继续 `UpdateCatalogs` 应用。catalog 是小文件、多下一次
   可接受；不匹配即中止本次资源更新、绝不提交 `ResourceVersion`（复用现有失败传播契约）。
4. **发布管线建远程 catalog 并回填身份**：`BuildAddressables` 步骤在 `BuildPlayerContent` 前置
   `settings.BuildRemoteCatalog = true`（`finally` 恢复，避免污染工程资产），构建后定位产出的
   `catalog_*.json`，计算 `Size`/`SHA-256` 写入本次 `UpdateInfo.ResourceCatalog`；再由既有签名步骤签。
5. **构建期门禁**：`HotUpdateSecurityBuildCheck` 增规则——计划含资源更新（`ResourceVersion` 增长）时
   清单必须携带合法 `ResourceCatalog` 且其文件真实存在于 staging，与运行时 `ValidateResourceCatalogFile`
   共用校验，杜绝"版本号涨了、身份没回填"的发布。

**为什么客户端要"多下一次 catalog 自己验"而不是改造 Addressables**：`Addressables.UpdateCatalogs`
下载与应用是原子的、无应用前回调钩子。要么侵入 Addressables 内部（脆、跨版本易碎、离线不可测），要么
在其之外加一道**下载—验签—放行**门。后者零侵入、与现有 `CatalogUpdateFlow` 的失败关闭语义同构、且
catalog 是小文件，代价可忽略。选后者。

**放弃了什么**：
- 不做行级/差量 catalog 校验（catalog 是一致性域整体，整文件身份即原子单元，与 ADR-006 片模型一致）。
- 不默认在**工程资产**里常开 `BuildRemoteCatalog`（只在发布步骤内临时置真 + `finally` 恢复），避免本地
  日常构建被远程 catalog 语义影响、也避免 `.asset` 长期变更引冲突。
- 不引第二套签名清单/公钥环（复用 `UpdateInfo` 签名与现有公钥轮换机制）。

**后果与迁移**：`UpdateInfo` 加一个可选字段，纯代码更新与老项目零迁移（`ResourceVersion` 不增长即不要求）；
资源热更首次真正闭合需一次真机发布演练验证（构建产出 catalog→回填身份→签名→客户端拉取验签→应用）。
契约与校验（第 1、2 步）纯逻辑可 EditMode 测；构建管线与客户端接线（第 3、4、5 步）须发布演练验证。

**实施路线（每步独立提交 + 门禁，可回退）**：
1. 契约 + 校验：`UpdateInfo.ResourceCatalog` + `UpdateSecurity.ValidateResourceCatalogFile` +
   `ValidateManifest` 门控 + `ReleaseManifestWriter` 校验 + EditMode 测（**离线可验**，本轮）。
2. 客户端下载—验签—放行门：接入 `CatalogUpdateFlow` / `ResourceManager`（**需发布演练**）。
3. 发布管线建远程 catalog + 回填身份（**需发布演练**）。
4. 构建期门禁 `HotUpdateSecurityBuildCheck` 扩规则（随第 3 步）。

## ADR-010：热更可见的 AOT 程序集整体免裁剪——按程序集粒度保留，保留集由 asmdef 引用图推导（2026-08-02）

**状态**：已实施。新增 `Editor/HotUpdateAotPreserveLinkXml.cs`（`IUnityLinkerProcessor`，出包期生成追加
link.xml）；强制重生成由 `forceRegenerate` 形参表达，两个出包入口——batchmode 的
`HybridCLRStreamingAssetsSync.SyncForBuildBatch` 与整包发布管线的
`HotUpdatePublisher.SyncToStreamingAssetsForBuild`——均置真，手工窗口/菜单入口为假。
仅在 `HybridCLRSettings.enable` 为真时生效。

**背景**：托管代码裁剪的可达性分析以 AOT 侧引用图为根，而热更 dll 不在这张图里——出包时它还不存在，
上线后还会被整个替换。于是「只被热更侧调用的 AOT 类型」在裁剪器看来是死代码。实测表现为 Player 能下载、
验签、安装补丁、加载 AOT 补充元数据，却在加载热更程序集时抛
`Could not load type 'Framework.Foundation.RedDotCatalog' from assembly 'Framework.Modules'`。

这类失败有两个恶劣性质：其一，**编辑器永远看不到**——编辑器是 Mono、不裁剪，全套 EditMode/PlayMode 测试
都不会触发；其二，**可以在出包之后才发作**——包已发到玩家手里，某个后续热更版本第一次调用某个当时无人
引用的 AOT API，补丁一推即崩，且再也无法靠改 Player 补救。

HybridCLR 自带的 `Generate/LinkXml` 挡不住第二种：它扫描**出包当刻**的热更 dll，只保留那一刻真实引用到的
成员。而热更的全部意义就在于代码会变。

**决策一：按程序集粒度整体保留（`preserve="all"`），不做类型/成员粒度。** 粒度选择等价于在承诺什么：
类型粒度承诺的是「出包当刻用到的那些成员在」，程序集粒度承诺的是「这些程序集的公开面在包的生命周期内
始终可用」。只有后者才是热更契约需要的那个承诺——热更 dll 是按这些程序集的**编译期引用**构建的，
少一个成员就是运行期崩溃。

**决策二：保留集由 asmdef 引用图推导，不手维护清单。** 以热更程序集为起点沿
`CompilationPipeline.GetAssemblies(AssembliesType.Player)` 的 `assemblyReferences` 求传递闭包，
再剔除热更程序集自身。asmdef 的 references 就是「热更侧被允许调用什么」的既有唯一声明，复用它可消除
清单漂移；工程加一条热更引用即自动纳入保留，不需要有人记得同步第二处。

不取 `compiledAssemblyReferences`（预编译 dll）：那份列表对每个程序集都会带出全量自动引用的 dll，
按整体保留会把无关第三方库一并锁死。预编译 dll 仍由 HybridCLR 生成的 link.xml 与常规可达性分析覆盖。

**决策三：出包入口强制重生成 HybridCLR 产物，不复用既有产物。** AOT 裁剪 dll、方法桥、link.xml、
AOT 泛型引用四样都是「当前代码 + 当前链接配置」的派生物，**齐全不等于同源**。按「文件在即跳过」复用，
Player 能构建、能加载热更程序集，却会在首次跨 AOT/解释执行边界调用时抛
`ExecutionEngineException - NotSupportNative2Managed`（缺方法桥）。自动化入口不接受这种静默失配。
手工菜单入口保持非强制，避免每次点同步都付几分钟全量生成。

**放弃了什么**：
- **不降低 `ManagedStrippingLevel`**：那是全局钝器，把引擎与 .NET 类库的裁剪一起关掉，包体代价远大于
  按程序集保留，且仍不表达「哪些程序集对热更有契约」这层意思——读者从设置面板看不出原因。
- **不依赖 HybridCLR 生成的 link.xml 作为唯一防线**：它按出包当刻的引用生成，与热更的可变前提相悖。
  两者叠加使用，本决策负责程序集粒度的下界。
- **不把 link.xml 作为静态文件入库**：保留集随 asmdef 变化，静态文件必然漂移；且不启用热更的工程不该
  被无条件施加保留。改为出包期按当时的引用图生成。
- **不区分「框架自有」与「第三方」程序集**：曾考虑只整体保留框架自有程序集、放过 TextMeshPro/UGUI 以省
  包体，但那会在热更侧留一个静默的洞——热更代码调一个当时没人用的 TMP API 即崩，失败形态与本决策要消除
  的完全一致。取全量闭包，代价记在下方。

- **不保留 Unity 引擎模块（`UnityEngine.*`）**：它们不经 asmdef references 进入引用图（走隐式引擎引用），
  故不在本决策的保留集内；也**刻意不额外补上**。`stripEngineCode` 的原生代码裁剪由托管侧使用分析驱动，
  把托管引擎代码整体保留等于变相关掉原生裁剪，移动端包体代价远大于收益。
  **残留风险**：热更代码调用一个 AOT 侧无人引用的引擎 API 时仍会 `MissingMethodException`
  （实测形态：`MethodNotFind UnityEngine.Debug::get_isDebugBuild`）。这不是理论风险——HybridCLR 生成的
  link.xml 只覆盖出包当刻热更 dll 真实引用到的引擎成员，出包后新调的引擎 API 不在其中。
  处置：热更侧只使用 AOT 侧已在用的引擎 API；确需新引擎 API 时，在工程自有 link.xml 里按**类型粒度**
  补保留项——这是引擎模块唯一可控成本的保留方式。

**后果与代价**：本工程实测保留 12 个程序集（Framework 五个 + HybridCLR.Runtime + PrimeTween.Runtime +
UniTask + Unity.Addressables + Unity.ResourceManager + Unity.TextMeshPro + UnityEngine.UI），这些程序集的
未使用托管代码不再被剪，包体与 IL2CPP 编译时间相应上升；引擎原生代码裁剪（`stripEngineCode`）不受影响。
不启用热更的工程完全不受影响。要收窄保留集，正确做法是收窄热更 asmdef 的 references——那同时也收窄了
热更侧的调用面，两者本就该一致。

## ADR-011：窗口焦点只在移动端代表进入后台（2026-08-03）

**状态**：已实施。`NetworkHostKind` / `NetworkHostProfile`（`Network/NetworkLifecycle.cs`）给出宿主形态与
规则，`NetworkManager.OnApplicationFocus` 按规则决定是否 `EnterBackground`。规则纯逻辑可测。

**背景**：网络层的后台态是一个很重的状态——`NetworkManager.OnUpdate` 在后台态下于入站消息泵之前整条
返回，于是入站派发、在途请求超时、心跳、重连退避同时停摆。这个代价只有在进程真的被系统挂起时才划算。

移动端进后台由 `OnApplicationPause` 权威通知，`OnApplicationFocus` 是部分平台漏发 Pause 时的兜底，
两者都指向同一件事。但焦点信号在其余形态里表达的完全不是这件事：

- 桌面窗口（独立包与编辑器）：玩家 alt-tab、点开浏览器都会失焦，进程一直在跑。把它当进后台，
  表现为切出去再切回来之前连接被冻住——在途请求连超时都不会触发，服务端按空闲回收连接。
- 无头进程（batchmode 的 CI、自动化联调）：Unity 恒报无焦点，网络层从启动起就是后台态，
  症状是"连得上、发得出、永远收不到"。

**决策**：焦点丢失是否等于进入后台，由宿主形态决定，只有 `Mobile` 为真。得焦一侧不加形态判断——
本形态虽不认失焦，Pause 仍可能已把状态置为后台，恢复判定必须照常走。

**为什么不改为"后台态只停心跳、保留入站泵"**：那会把一个被系统挂起的进程假装成活着的，
后台态的全部意义正是承认"这段时间我们什么都做不了"，恢复时才需要按后台时长决定探活还是废弃旧连接。
问题不在后台态的语义，而在谁有资格宣告它。

**为什么用编译期宏而非 `Application.isMobilePlatform` 判定形态**：后者在编辑器下的取值随激活构建目标
漂移，会让"编辑器里点开别的窗口是否冻网络"取决于当前切到了哪个平台——这种依赖不该存在。

**放弃了什么**：不再让桌面端借焦点做省电/省流量的连接挂起。真需要时应由业务显式调用，
而不是从一个平台语义不一致的信号里推断。

**残留风险**：桌面端与无头进程失焦期间不再暂停重连退避与心跳超时，长时间挂机切出会照常消耗重连预算。
这与"进程还活着就该维持连接"一致，不作处理。

---

## ADR-012：请求-响应返回结果对象，失败原因不再塌缩成 null（2026-08-07）

**状态**：已实施。`Network/NetworkResult.cs` 定义 `NetworkResultStatus` 与 `NetworkResult<T>`，
`INetworkService.RequestAsync` 与 `NetworkManager` 的两个重载改为返回 `UniTask<NetworkResult<TResp>>`。

**背景**：`RequestAsync` 此前以 `null` 表示"没拿到响应"，而能走到这一步的失败原因有八种：未连接、
离线排队被拒（非幂等或队列满）、取消令牌触发、发送背压、等待超时、被全局错误码拦截器消费、
响应反序列化失败、离线队列 TTL 到期未发出。它们的正确处置完全不同——超时与背压值得重试，
取消绝不能重试，非幂等被拒重试就是重复扣款，反序列化失败是本端 bug 而非网络问题。

塌缩成 `null` 之后，调用方只能写"重试一次看看"或"当作失败"，两种都错。壳工程里
`GameServerSession` 的日志把这点暴露得很清楚：`SESSION_BIND_FAIL ... 无响应（超时或连接已断）`
——它自己也分不清是哪一种，只能把可能性都列出来。

**决策**：返回值改为 `NetworkResult<TResp>`：带 `Status`、`Value`，以及 `IsSuccess`。
判定重试与否由调用方按 `Status` 决定，框架不替它选——重试策略与业务幂等性绑定，框架无从知晓。

`Value` 仅在 `Status == Success` 时非空；`IsSuccess` 同时要求 `Value` 非空，
避免"状态成功但反序列化产出 null"这种半成功状态被当成功用。

**为什么不用异常**：请求失败在网络层是常态而非异常，`await` 处处 try/catch 会让调用点更难读，
也会把超时这种可预期路径变成昂贵的栈展开。

**为什么不保留 `null` 重载做兼容**：留着它就等于留着默认的错误写法，新代码会继续用最短的那个。
调用面很小（接口 2 个签名、`NetworkManager` 内部 3 处、壳工程 3 处、测试零引用），一次改完更干净。

**放弃了什么**：调用方不能再写 `if (resp == null)` 一把梭，最短路径变成 `result.IsSuccess`
再取 `result.Value`，多一层。这是刻意的：让"没区分失败原因"这件事在代码里显形。

**残留风险**：`Status` 是枚举，未来新增失败类别时既有 `switch` 不会编译报错。
故要求调用方按 `IsSuccess` 判成功、按具体 `Status` 判特例，不写穷举 `switch` 的 default 兜底逻辑。

---

## ADR-013：前后台切换进入模块与业务契约——切后台是移动端最后一次可靠的保存时机（2026-11-21）

**状态**：已实施。`IFrameworkModuleAppLifecycle`（`Core/Modules/FrameworkModuleHost.cs`）为模块可选契约，
`FrameworkModuleBase` 默认空实现；`FrameworkModuleHost.BroadcastApplicationPause` 广播；
`GameEntry.OnApplicationPause` 依次驱动框架组件 → 中间层模块 → `GameMessage.ApplicationPauseChanged`（9009，参数 bool）。
红点模块在切后台时做已看版本检查点保存。

**背景**：框架里"账号级状态何时落盘"的唯一挂点是账号退出——`OnAccountExit` 在登出与
`OnApplicationQuit` 时触发。但移动端进入后台后，系统回收进程是直接杀掉，不会再有 `OnApplicationQuit`。
于是红点"已看版本"这类只在退出时保存的状态，在最常见的离开方式（切后台后被系统回收）下整段丢失，
表现为玩家下次启动看到已读过的红点重新亮起。业务层同样只有 `OnBusinessExit` 一个退出钩子，处境相同。

框架组件早有 `FrameworkComponent.OnApplicationPause`，但中间层模块与 L3 业务都拿不到这个信号。

**决策**：

1. 模块侧新增**可选**接口 `IFrameworkModuleAppLifecycle.OnApplicationPause(bool)`，宿主按接口探测广播，
   运行阶段异常隔离、跳过 Faulted 模块，与其它运行期回调一致。
2. 业务侧经 `EventManager` 收 `GameMessage.ApplicationPauseChanged`，不新增 `GameEntry` 静态钩子
   （ADR-003 补遗：静态门面冻结）。
3. 顺序固定为 组件 → 模块 → 业务：网络/埋点先完成自身挂起，模块与业务的保存发生在框架状态已确定之后。
4. 只转发 `OnApplicationPause`，不从 `OnApplicationFocus` 推断（ADR-011：焦点只在移动端代表后台，且仅为漏发兜底；
   保存语义按 Pause 足够，重复保存无害但没必要）。

**为什么不直接给 `IFrameworkModule` 加成员**：直接实现该接口的 L3 模块会因缺成员编译失败。
默认接口方法需要 C# 8 运行时支持，IL2CPP 下对热更程序集的可用性没有把握，不值得为一个回调冒险。

**为什么检查点保存不清运行态**：切后台后玩家多半会回来，清掉运行态等于强制一次重新加载；
检查点只是"把现在的样子先写下来"，与退出时的终结保存是两件事。

**放弃了什么**：不提供"切后台时等待异步保存完成"的阻塞语义。`OnApplicationPause` 是同步回调，
存档写盘走线程池异步完成；iOS/Android 给后台留的时间对单个小存档足够，但不做保证。
关键数据（付费、进度）仍应在发生时即时保存，而不是攒到切后台。

**残留风险**：`Analytics` 与网络层已在组件阶段处理前后台，业务若在 9009 回调里再发网络请求，
请求可能在进程被挂起时中断——这与业务在任何时机发请求的风险相同，由 `NetworkResult.Status` 体现。

---

## ADR-014：确定性模拟原语独立为零依赖叶子程序集 `Framework.Determinism`（2026-11-23）

**状态**：已实施。`Determinism/`（`Framework.Determinism.asmdef`，`noEngineReferences: true`，零引用）
提供 `Fix64` / `FixVector2` / `DeterministicRandom` / `StateHasher` / `TickCommandQueue<T>` /
`FixedStepAccumulator`；`Tools/ci/check-asmdef-deps.ps1` 以 R7 固化"零引用、无引擎"。

**背景**：框架面向"强联网、长期运营"的移动项目，但缺少实时对战最底层的一块——
可在多端逐位复现的模拟原语。实时对战（帧同步、服务端校验、录像回放、断线重连追帧）的共同前提是：
同一初始状态 + 同一指令序列 ⇒ 同一结果。`float` 运算在不同 CPU/编译器/IL2CPP 优化下不保证逐位一致，
`System.Random` 的算法不属于 .NET 契约、跨运行时可能不同，`Dictionary` 的遍历序在删除后不稳定。
这三处任何一处混进逻辑层，联机就会在若干分钟后静默不同步，且极难复现。
首个落地方是 L3 实时对战业务（建筑产兵 + 自动推进的 1v1），后续的服务端校验也要跑同一份逻辑。

**决策**：

1. 新建叶子程序集 `Framework.Determinism`：`noEngineReferences: true`、`references` 为空、命名空间
   `Framework.Determinism`。只放与玩法无关的确定性原语：
   - `Fix64`：Q47.16 定点数（`long` 原始值、16 位小数），四则/比较/取整/整数开方全部为整数运算；
   - `FixVector2`：二维定点向量（长度、归一化、`MoveTowards`）；
   - `DeterministicRandom`：PCG32，算法写死在本仓库，状态可导出/恢复以支持快照；
   - `StateHasher`：FNV-1a 64 位状态摘要，供"每 N 帧对一次哈希"的不同步检测；
   - `TickCommandQueue<T>`：按逻辑帧排队的指令表，同帧内按 (发出方, 发出方内序号) 稳定排序，迟到指令拒收；
   - `FixedStepAccumulator`：把渲染帧的真实耗时折算成"本帧该推进几个逻辑帧"，带追帧上限与插值系数。
2. 门禁 R7：该程序集必须零引用、无引擎引用；其余规则按 rank 0 的核心层处理。
3. 业务的战斗逻辑程序集只引用 `Framework.Determinism`（不引用 `Framework` / `Foundation` / UnityEngine），
   从而可原样编进服务端（ServerBase 以源码链接方式共享）。

**为什么不放进 `Framework.Foundation`**：Foundation 引用 UniTask 且未声明无引擎，放进去等于让服务端
也得拖上 UniTask/UnityEngine 的编译依赖。ADR-003 补遗"边界硬化优先改可见性而非拆 asmdef"针对的是
同一职责内的过度拆分；这里的切分依据是**编译目标不同**（需要脱离 Unity 编译），不是可见性问题。

**为什么是 Q47.16 而不是 Q31.32**：乘法用 `long × long` 后右移，Q47.16 下只要两乘数之积的真实值
小于 2^31 就不溢出，足够覆盖地图坐标、血量、伤害倍率；Q31.32 精度更高，但乘法需要 128 位中间值，
C# 9 下要手写拆分乘法，热路径更慢且更容易写错。16 位小数（约 1.5e-5）对 RTS 级的移动与伤害足够。

**放弃了什么**：
- 不提供三角函数。逻辑层只需要"朝目标移动"与距离比较，朝向角度归表现层用 `float` 自行计算；
  真有旋转需求时再补查表实现。
- 乘法溢出不做运行时检查（检查本身确定，但会让热路径多一次分支）。约束写在 `Fix64` 注释里，
  由业务在数值设计期保证量级。
- `TickCommandQueue` 不负责网络收发与补帧，只负责"同一批指令在各端以同一顺序生效"。

**残留风险**：
- 确定性还取决于业务侧纪律：逻辑层不得读 `UnityEngine.Time`、不得遍历 `Dictionary`/`HashSet` 决定
  行为顺序、不得用 `float`。程序集零引用只能挡住前两者中的引擎部分，`float` 仍需代码评审把关；
  业务逻辑程序集宜配一条"每帧状态哈希 + 同输入双跑对比"的 EditMode 测试做兜底。
- `ToDouble`/`ToFloat` 仅供表现层和调试，若被写回逻辑状态会重新引入浮点。

---

## ADR-015：配表读取语义统一——行序、空单元格与枚举各只有一套口径（2026-12-01）

**状态**：已实施。`SQLiteHelper.QueryConfigTable<T>` 两条读取路径同一排序口径；
`ExcelExporter` 对非 string 列的空单元格写 SQL `NULL`；新增 `ConfigEnumParser`（ConfigData/）作为
运行期三条路径与导出期校验共用的唯一枚举口径；`ExcelDataValidator` 在导出期逐格校验枚举。

**背景**：下游项目把帧同步战斗配表迁进框架原生管线（Excel → ConfigPipeline → config.db）时，发现
同一张表的读取结果取决于它走哪条读取路径，而路径由"行类型里有没有数组/列表/值对象列"决定：

1. **行序**：强类型解析路径（逐列查询再按行拼回）带 `ORDER BY`；直接映射路径（SQLite-net 整行映射）
   不带，List 表的行序只是 SQLite 全表扫描的实现顺序。给表加一列数组就换了一条路径。
2. **空单元格**：导出器对空单元格一律写空文本 `''`。直接映射路径把 `''` 按整数读成 0，强类型解析
   路径把它当空值——`int?` 列一边读回 0、一边读回 null。general 表又是第三种：`int?` 读回 0、
   `string` 读回 null、空数组读回 null。
3. **枚举**：直接映射路径用 SQL `CASE` 精确匹配名字，匹配不上落回原文本、再被按整数读成 0（静默错值）；
   强类型解析路径与 general 表 `Enum.Parse(ignoreCase: true)`，未知名字抛异常；module 编译器
   （红点/引导/窗口）又各自 `Enum.TryParse(ignoreCase: true)`。
   未定义的数字（如 `7`）在两条 `Enum.Parse` 路径上会变成一个不存在的枚举值。

三者的共同点：**配表的含义不应依赖读取实现**。帧同步把这个问题放大——同一份数据读出不同的值，
各端逻辑就会分叉。

**决策**：

1. **行序**：两条路径统一由 `GetConfigTableOrderExpression` 给出 `ORDER BY`：有 `[PrimaryKey]` 按主键，
   否则按 rowid（取 `rowid`/`_rowid_`/`oid` 中第一个未被同名列遮蔽的别名）。导出器每次整表重建、按 Excel
   行顺序插入，故 **List 表行序 = Excel 行序** 成为契约而非巧合。主键表 `ConfigBase.GetAll()` 的顺序
   仍不属于契约（字典值序），需要稳定顺序的调用方自行按主键排序。
2. **空单元格**：只有 `string` 列存 `''`，其余列一律存 `NULL`，读取语义只有一张表：

   | 列类型 | 空单元格读回 |
   |---|---|
   | `string` | `""`（不是 null） |
   | 可空类型 `T?` | `null` |
   | 数值 / `bool` / 枚举 | `default(T)`：0 / false / 值为 0 的成员 |
   | 数组 / `List<T>` | 空数组 / 空列表 |
   | 其他引用类型（值对象） | `null` |

   这张表由 `ConfigCellValueParser.GetEmptyValue` 唯一实现，强类型解析路径与 general 表共用；
   直接映射路径由 SQLite-net 对 `NULL` 的处理（不赋值，保留属性默认值；可空类型为 null）天然吻合，
   以单测锁住。可空标量列（`int?`/`bool?` 等）按底层类型的列亲和与编码写入——按原文本写入时
   `bool?` 的 `'true'` 会被直接映射路径按整数读成 false。`NULL` 写进 `INTEGER PRIMARY KEY` 会被 SQLite 当成"自动分配 rowid"，故导出器对
   Keyed 表首列为空直接报错，校验器的空主键判断同时覆盖纯空白文本。
3. **枚举**：口径定为
   - 成员名**区分大小写**（序数比较），首尾空白忽略；
   - 接受整数文本，但必须是已定义成员的值；
   - `[Flags]` 枚举用 `|` 连接成员名表示组合（`Read|Write`），整数须完全由已定义位组成；
     非 Flags 枚举不接受 `|`；逗号保留给数组分隔，不作组合符；
   - 其它一律报错，错误信息列出全部可选成员名。

   `ConfigEnumParser` 是唯一实现：强类型解析路径、general 表、导出期校验与 module 编译器都调用它。
   直接映射路径不再在 SQL 里翻译枚举——含枚举列的行类型改走强类型解析路径，SQL `CASE` 表达式删除，
   "落回原文本再按整数读成 0"的通路随之消失。导出期 `ExcelDataValidator` 按生成代码的命名空间可见性
   （`{生成命名空间}.Data` 及其父级、全局、生成文件的 using 集合）把类型名解析为枚举，逐格校验，
   报错写明表/行/列/可选值；非可空枚举列留空而枚举没有值为 0 的成员时也报错（否则读回未定义值）。

**为什么区分大小写**：直接映射路径本来就区分大小写（只是错了会静默成 0），能在它上面正确工作的数据
必然是精确大小写；忽略大小写还会在成员名仅大小写不同时产生歧义。导出期校验保证库里只剩规范拼写，
服务端 TSV 与契约投影看到的也是同一拼写。

**放弃了什么**：
- 不把直接映射路径整体并入强类型解析路径。逐列查询比 SQLite-net 整行映射慢，纯标量表（多数表）
  没有理由付这个代价；两条路径的一致性改由单测按"有/无数组列 × 各类型 × 空/非空"的矩阵锁住。
- 不对空单元格提供"按列声明默认值"。默认值约定属于业务语义，留给业务层或导出期自定义校验。
- 枚举类型名解析失败（类型尚未编译，例如同一轮新加的枚举与新表）时导出期跳过该列校验，由运行期
  `ConfigEnumParser` 抛出明确异常兜底——不会静默，但发现时机从导表推迟到首次加载。
- 服务端 TSV 不引入 NULL 表示：TSV 中空单元格对所有类型都是空字段，服务端按声明类型套用上表即可
  对齐（服务端生成类把可空/集合/枚举列映射为 `string`，由业务自行解析，这一差异写入 README）。

**兼容性**：`int`/`bool`/`string`/`int[]` 四类列的读取结果不变（以单测锁住）。行为变化的只有：
`int?` 等可空列空单元格读回 null（此前直接映射路径为 0），`bool?` 非空值在直接映射路径上读对（此前恒为 false）；general 表 `string` 空值读回 `""`（此前 null）、
空数组/列表读回空集合（此前 null）、可空空值读回 null（此前 0）；枚举小写写法、未定义数字导出即报错；
主键表直接映射路径按主键序读出（只影响字典值序）。下游影响清单见本次提交说明。

---

## ADR-016：配表契约投影——按表登记生成纯 C# 契约行、映射器与指纹（2026-12-01）

**状态**：已实施。`Editor/ExcelTool/ConfigContractProjection*.cs`：规则资产 `ConfigContractProjectionAsset`
（`Assets/Editor/ExcelTool/ConfigContractProjection.asset`，不存在即关闭）、生成器、`IConfigArtifactExporter`
接入管线、`IBuildValidator` 逐字比对门禁。

**背景**：需要把配表喂给"纯 C# 逻辑层 / 服务端"的项目（ADR-014 的确定性逻辑程序集只引用
`Framework.Determinism`），不能直接使用 `HotUpdate.Config.Data` 的生成类——它们带 SQLite 特性、
依赖 `Framework` 程序集。于是每张表都要手写三样机械代码：纯 C# 契约行类、生成类 → 契约类的映射器、
按列顺序的确定性指纹函数。每加一列要同步三处，漏一处不会编译失败，只会让指纹或映射悄悄缺列。

**决策**：

1. **按表登记、默认关闭**：新的并列规则资产，而不是扩展 `ConfigExportRuleAsset`——后者描述"表进不进
   哪条管线、什么形态"，投影描述"表要不要再多一份契约产物"，两者独立演进；项目侧不建资产即零影响。
   每张表声明：契约输出目录、命名空间、类名、排除列、是否生成指纹、可选组名；组声明聚合类名与输出目录。
2. **三类生成物**：
   - 契约行类：`sealed class`，只 `using System;`/`System.Collections.Generic`（生成指纹时加
     `Framework.Determinism`）。列类型映射 `int`/`long`/`bool`/`string`/`float`/`double`，
     `int[]` → `IReadOnlyList<int>`；其它类型导表期报错（应排除或改类型）。启用指纹的表出现
     `float`/`double` 导表期报错（ADR-014：逻辑层不得用浮点）。表名/形态/主键作为常量写在类上。
   - 映射器（热更配置侧，默认 `HotUpdate.Config.Projection`）：Keyed 表按主键升序（整数按数值、
     字符串按序数）、List 表保持表序、General 表映射为单个对象；数组复制后再交出，契约对象不与
     配置缓存共享可变状态。组映射器 `FromTables(...)` 与 `FromConfigManager(...)` 组装聚合对象。
   - 指纹：`AppendFingerprint(StateHasher)` 按声明列顺序喂入，数组先喂长度；排除列不参与。
     表级重载先喂行数；聚合类按组内声明顺序逐表喂入表名与内容。
3. **输出确定**：无时间戳，换行固定 `\n`，UTF-8 无 BOM，表/列顺序取声明顺序。生成文件首行带标记，
   门禁据此识别"我们生成的文件"。
4. **门禁**：`IBuildValidator` 在 CI 资源门禁中从 Excel 重新生成并与磁盘逐字比对（比对前去掉 `\r`，
   容忍 Windows 工作区换行），缺文件、内容不同、带标记但已无规则的残留文件都判失败，
   让"改了表没重新导出"在 CI 失败。
5. **只做机械投影**：数值换算（如千分比 → 定点数）、跨表校验、默认值约定不进框架，由业务在契约
   之上自行完成。

**放弃了什么**：
- 不生成服务端加载器：契约类只是 POCO，服务端从 TSV 或自有存储填充，由业务决定。
- 不支持枚举/值对象/可空类型列进入契约：它们要么引入对非 System 程序集的引用，要么带业务语义；
  需要时排除该列，业务在契约外自行映射。
- 不把聚合映射器绑定到某种"表来源"接口：`FromTables` 接收已加载的表实例，`FromConfigManager` 是
  便捷重载；直接读库文件等自定义来源由业务调用逐表映射器组装。
- 现有生成类（`Data`/`Table`）输出保持原样（含生成时间文件头），本 ADR 不改变它们。

## ADR-017 内容发行确认前的业务准入

**状态**：已采纳。

框架提供 `GameEntry.OnBeforeContentCommit` 同步只读校验钩子，两种启动模式均在 `BeginCommit` 之前调用。
业务在加载期安装钩子，可抛异常拒绝当前内容；框架不捕获为成功、不提升 LKG，沿 LaunchFlow 既有未确认内容回滚路径处理。
钩子不能进入登录、修改用户存档或产生不可回滚副作用。已加载 DLL/Catalog 不能进程内卸载，失败后必须中止当前启动并重启恢复。
未注册的框架壳维持原有行为，框架不引用或识别任何游戏规则。业务须在安装生命周期内幂等覆盖自己的挂点。

## ADR-018：音效声道调度、常驻资源与设置持久化；特效按类别分配预算（2026-12-04）

**状态**：已采纳。

**背景**：业务（首个是 TotalWarfare V-1 战斗反馈）一个渲染帧内可能触发几十次同名音效与特效。原 `AudioManager`
池耗尽即新建 `AudioSource`、每次播放都异步加载、`position == Vector3.zero` 隐式当 2D、没有衰减 / 音高 / 音量随机参数、
音量重启即丢；`VfxScheduler` 只有一个总数，低价值的命中特效可以把必杀、升级特效挤出预算。

**决策**：

1. **声道调度纯核 `SoundVoiceScheduler`**（不依赖 UnityEngine）：按地址限并发（超出挤掉同地址最早的一个）与最短间隔（拒绝），
   按设备档位限总声道（`DeviceTierResourceTuning.MaxConcurrentSounds`：16 / 24 / 32）；总声道满时只挤掉优先级**严格更低**
   的最早声音，同级或更高则拒绝新声音，避免同级互挤造成的“断音风暴”。`AudioSourcePool` 不再超出总声道新建。
2. **逐声音参数 `SoundProfile`**（引用类型，业务按音效缓存一份，播放时零分配）：音量与随机幅度、音高范围、优先级、
   并发上限、最短间隔、空间模式与衰减（Min / Max 距离、Linear / Logarithmic、Spread，固定关闭多普勒）。
   参数到 `AudioSource` 的换算是纯函数 `SoundParameterResolver`，随机源可注入以便单测。
3. **2D / 3D 显式化**：`PlaySoundAsync` 的位置参数改为 `Vector3?`，`null` 为 2D、有值为 3D；`SoundProfile.Spatial`
   可强制 2D / 3D。原点是合法的世界坐标，不再被当成“未指定”。传 `Vector3` 的既有调用源码兼容。
   俯视 / 第三人称等镜头下听者放在哪里属于业务（框架只提供衰减参数）。
4. **常驻资源**：`RegisterResidentClip(address, clip)` 让业务登记自己持有的 `AudioClip`（运行期生成、Resources 加载等）；
   `PreloadAsync(addresses)` 经 `ResourceManager` 加载并常驻，返回 `AudioPreloadGroup`，释放即退租。两者统一按引用计数管理，
   播放中的声音也计一次引用，登记方提前释放不会让在播的声音失去资源。常驻资源可经同步的 `TryPlaySound` 播放（不加载、
   不分配、不跨帧），异步接口命中常驻时也不再加载。
5. **设置持久化**：主 / 音乐 / 音效音量与静音经 `IAudioSettingsStore` 读写，默认实现走 `SaveManager` 的设备级偏好
   （键 `Framework.Audio.*`，不分账号）。`OnInit` 读取；修改只置脏，`OnUpdate` 去抖 0.5 秒落盘，`OnShutdown` 强制落盘，
   避免拖动滑条时每帧写 PlayerPrefs。
6. **特效类别预算**：`VfxScheduler.ConfigureCategory(category, cap, reserve, priority)`，类别是业务定义的整数，框架不认识
   任何业务名词。准入顺序：类别上限 → 总预算扣除其他类别**未用满的预留** → 满时挤掉优先级严格更低、且不动用其预留的最早一项；
   本类别预留未用满时保证准入。未配置类别（类别 0）的行为与原先完全一致。`VfxManager.GetInstance(handle)` 供业务在播放后
   做染色等一次性调整。
7. **点击反馈钩子**：`UIExtensions.ClickPerformed` 在经 `AddClick` 绑定的点击真正生效（未被长按 / 拖拽抑制）时触发，
   供业务挂点击音效等反馈；与 `UITracker` 埋点开关无关。`AppendClick` 是追加监听，不重复触发。

**放弃了什么**：

- 没有把“同一渲染帧内多次事件合并为一次带强度的播放”做进框架：哪些事件可以合并、合并后如何表达强度是业务语义，
  框架只保证声道层面的上限与间隔。
- 没有做混音分组（AudioMixer Group）与侧链压缩：当前三档音量足够，引入 Mixer 资产会让纯代码装配的工程多一份资源依赖。
- 没有让 `VfxManager` 进 `GameEntry` 管理清单：维持 opt-in，由业务按场景创建与销毁。

## ADR-019：登录前的准入钩子（2026-12-27）

**状态**：已采纳。

**背景**：登录请求带设备标识。隐私同意要求"先同意、后登录"，而框架在启动完成后立刻恢复旧会话或自动登录，业务没有机会插在中间。
已有的 `OnBeforeBusinessEntry` 在登录之后，`OnBeforeContentCommit` 是同步只读校验，都不能等待玩家操作。

**决策**：`AppFlow` 在每次登录活动之前执行 `BeforeLoginAsync`，由 `GameEntry.OnBeforeLoginAsync` 暴露给业务。

- 放在主循环里而不是启动流程末尾：登出、撤回同意之后回到登录前必须重新判断。
- 失败关闭：准入抛异常时不登录，隔 1 秒重来。其余钩子的异常是隔离后继续，准入不能这样，否则一次界面加载失败就等于替玩家同意。
- 框架不提供同意界面，也不规定拒绝之后怎么办，这些随市场与项目而变。

**放弃了什么**：没有在 `LoginFlow` 里内置隐私判断。准入的内容不止隐私（公告、维护、年龄确认），框架只保证时机与失败语义。

## ADR-020：启动加载页常驻为过场遮罩（2026-12-28）

**状态**：已采纳。

**背景**：启动加载页在启动流程结束时淡出并销毁，而登录、进入业务、业务切换场景都还要等网络与资源，这几段画面是空的。
自动访客登录失败时没有任何界面，玩家只看到空场景。

**决策**：加载页不销毁，由 `ScreenCover` 决定显隐，经 `GameEntry.Cover` 暴露。

- 按持有计数而不是开关：启动、登录、业务入口与业务自己的切换由不同代码负责，前一段放开时后一段可能已经开始，
  开关会互相覆盖，计数保证首尾相接。
- 显示立即生效、只有隐藏淡出：旧画面往往在同一帧就被拆掉，淡入会露出空场景。
- `Reveal` 单列：切换途中要玩家操作的界面在遮罩之下，掀开不等于切换结束。
- 自动登录失败复用加载页的错误面板，重试由玩家触发，不自动循环。

**放弃了什么**：加载页的背景图常驻内存。没有做淡入、进度聚合与最短显示时长，业务需要时再加。

## ADR-021：启动失败后按进程状态决定重试、补提交还是重启（2026-12-29）

**状态**：已采纳。

**背景**：启动失败后玩家点"重试"，流程把所有步骤从头执行一遍。失败发生在热更程序集装入之后时，这必然再次失败：

- HybridCLR 为每个热更程序集预留一个占位，装入后再装同名程序集直接抛 `reloading placeholder assembly is not supported!`，
  与内容是否变化无关；编辑器取的是已编译的程序集，所以编辑器里看不到。
- 就算能重装也不对。失败时待确认内容已回滚到上一版，进程里却是新代码；服务端还可能已换成更新的版本。
- 业务入口会注册事件与钩子，失败时可能只注册了一半，没有办法收回。

**决策**：重试之前先看进程处于哪个阶段。

| 失败时 | 内容 | 给玩家的出路 |
|---|---|---|
| 还没装入任何程序集（含第 8 步读不到文件） | 回滚 | 重试：重新执行所有步骤 |
| 已开始装入：装到一半、入口返回 false 或抛异常、`OnBeforeContentCommit` 拒绝 | 回滚 | 只有退出按钮，提示重新打开；返回 `LaunchFlowOutcome.BlockedOnRestart` |
| 业务已启动，确认提交写盘失败 | 不回滚 | 重试：只补完提交，不重新准备内容、不再启动业务 |

- "已开始装入"由 `HotUpdateManager.AssemblyLoadStarted` 记录，在第一次装入之前置位：装入中途抛异常时，无从得知运行时登记到了哪一步。
- 第 8 步先读齐全部程序集再装入，读取失败因此不会留下半套程序集，仍可重试。
- 重复装入、重复启动业务入口都直接抛异常，不依赖调用方记得判断。
- 代码槽与内容事务改为写盘成功后才更新内存状态。补提交在同一进程里进行，若内存先于磁盘前进，重做时会跳过没落盘的那一步，
  下次启动便只有代码退回旧版本。
- 补提交期间玩家退出也安全：提交日志没落盘则下次启动整体回滚，已落盘则整体前滚。

**放弃了什么**：

- 没有在代码版本不变时复用已装入的程序集继续启动。业务入口能否安全地再执行一次只有业务知道，框架不能替它担保，而重启的代价只是几秒。
- 没有做应用内自动重启：iOS 不允许，Android 需要各厂商适配。

## ADR-022：区分本地读档结果，写入前留存未能读取的文件（2026-12-30）

**背景**

首次使用、存储暂不可读和内容无效都会得到默认实例。连续写入会轮换掉主档和备份，主档失效时还可能把唯一可用的备份覆盖。

**决策**

- L1 的 `ISaveService` 和 `SaveManager` 提供 `LoadWithStatusAsync<T>`，通过只读结果返回数据和状态。
  读取顺序为主档、备份。两份都没读成功时，任一文件发生 IO 错误就允许调用方重试，其次报告内容无效，只有都不存在才报告无档。
  迁移回调抛错归入内容无效并记录错误。恒需数据的调用方可继续用 `LoadAsync<T>` 取得同一结果中的数据。
- 管理器按完整路径记录失败的文件，重读主档成功或删除时清除相应标记。下次写入在档案锁和共享 IO 锁内先改名，再写盘。
  主档和备份各保留最早三份，满额后停止追加，仍允许写入。失败的主档不参与备份轮换。改名失败则中止写入。

**取舍**

读档时不移动文件，给调用方原地重试的机会。标记只在当前管理器内有效，留存文件不参与自动读档。
状态判断属于读档调用方的职责，因此通过服务接口也可取得结果。包外自行实现该接口的调用方需要补充新方法。
