# SaveManager 使用指南

## 概述

`SaveManager` 是框架的本地数据持久化层，采用三层架构：

> **账号隔离**：每个账号有独立的存档目录，同一设备多账号数据完全隔离。  
> 登录后调用 `SetCurrentUser(cid)` 即可，所有存档自动走该账号目录。

| 层级 | 适用数据 | 实现 |
|------|---------|------|
| **SaveManager.SaveAsync** | 游戏存档、玩家进度、背包等结构化数据 | JSON + AES-128-CBC 加密 + HMAC-SHA256 完整性校验 |
| **SaveManager.SetPref** | 设置项（音量、语言、画质等） | PlayerPrefs（轻量 K-V） |
| **SQLite（可选）** | 背包、邮件等有查询需求的数据 | 复用框架已有 SQLiteHelper |

---

## 账号隔离（多账号同设备）

同一设备登录不同 CID 账号时，存档自动隔离在各自目录下：

```csharp
// 登录成功后调用一次（CID 会被自动净化，防止路径注入）
SaveManager.Instance.SetCurrentUser("10001");

// 之后所有存取自动走账号目录
await SaveManager.Instance.SaveAsync(playerData);

// 切换账号
SaveManager.Instance.SetCurrentUser("20002");
await SaveManager.Instance.LoadAsync<PlayerData>();

// 退出登录，切回 guest 目录
SaveManager.Instance.ClearCurrentUser();
```

**PlayerPrefs 是全局的，不区分账号**（适合音量、语言等设备级别设置）。  
如果需要账号级别的设置，把数据放进继承 `SaveData` 的类里存档文件中。

---

## 快速上手

### 1. 定义存档数据类

```csharp
using System;
using Framework.Save;

[Serializable]
public class PlayerData : SaveData
{
    public string nickname  = "";
    public int    level     = 1;
    public float  coins     = 0f;
    public long   playTime  = 0L;   // 累计游戏时长（秒）
}
```

> **注意**：`[Serializable]` 是必须的，`SaveManager` 内部使用 `JsonUtility` 序列化。
> `JsonUtility` 不支持 Dictionary，如需复杂数据结构请使用列表或自定义封装。

---

### 2. 写档

```csharp
// 推荐：await 确保写入完成
var data = new PlayerData { nickname = "玩家001", level = 5 };
await SaveManager.Instance.SaveAsync(data);

// 多档位（slot 0 是默认档，slot 1/2 可用于备用存档）
await SaveManager.Instance.SaveAsync(data, slot: 1);

// 不关心写入时机时可用同步触发（内部 Forget）
SaveManager.Instance.Save(data);
```

---

### 3. 读档

从主线程调用 `SaveManager` 或 `ISaveService` 的 `LoadWithStatusAsync<T>`。先检查 `Status`，再决定是否使用 `Data`。

```csharp
var result = await SaveManager.Instance.LoadWithStatusAsync<PlayerData>();
if (result.Status == SaveLoadStatus.IoError || result.Status == SaveLoadStatus.InvalidData)
{
    // 暂停写入默认数据，由调用方决定后续处理。
    return;
}
var data = result.Data;
```

| `SaveLoadStatus` | `Data` 的来源 |
|---|---|
| `NotFound` | 主档和备份都不存在，返回新实例 |
| `LoadedPrimary` | 主档读取成功 |
| `LoadedBackup` | 主档缺失或读取失败，读取备份成功 |
| `IoError` | 没有读到可用数据，至少一份发生 IO 异常，返回新实例，可稍后重试 |
| `InvalidData` | 没有读到可用数据，解析、校验、解密或迁移失败，返回新实例 |

先读主档，再尝试备份。两份都没读成功时，IO 异常优先于内容无效。打开时文件或目录已消失按缺失处理。
框架不会自动重试。只需要数据时可调用 `LoadAsync<T>`，它直接返回同一次读取的 `Data`。

**失败文件的留存**

读档不改动文件。管理器按完整路径在内存中记录读取失败的文件，重读主档成功会撤销该档的全部标记。
下次写入前，失败的主档和备份分别在同目录改名为 `<原文件名>.unreadable-1` 至 `.unreadable-3`。
每个原文件名只保留最早三份。满额后仍可写入，坏主档不会覆盖可用的备份。
改名失败时 `SaveAsync` 抛出异常并停止写入。留存文件不参与自动读档。

```csharp
// 无档或读取失败时返回新实例
var slot1 = await SaveManager.Instance.LoadAsync<PlayerData>(slot: 1);
```

---

### 4. 检查 / 删除存档

```csharp
// 只检查主档是否存在
if (SaveManager.Instance.HasSave<PlayerData>())
{
    Debug.Log("有存档");
}

// 各删除入口同时清除对应范围的备份、留存文件和待留存标记
SaveManager.Instance.DeleteSave<PlayerData>(slot: 0);
SaveManager.Instance.DeleteCurrentUserSaves();

// 删除全部存档
SaveManager.Instance.DeleteAllSaves();
```

---

### 5. 玩家设置（PlayerPrefs）

Key 常量统一定义在 `PlayerSettings`，不要在代码中写裸字符串：

```csharp
using Framework.Save;

// 写设置
SaveManager.Instance.SetPref(PlayerSettings.MusicOn, false);
SaveManager.Instance.SetPref(PlayerSettings.MusicVolume, 0.8f);
SaveManager.Instance.SetPref(PlayerSettings.Language, "en-US");

// 读设置（带默认值）
bool  musicOn = SaveManager.Instance.GetPref(PlayerSettings.MusicOn, defaultValue: true);
float vol     = SaveManager.Instance.GetPref(PlayerSettings.MusicVolume, defaultValue: 1f);
string lang   = SaveManager.Instance.GetPref(PlayerSettings.Language, defaultValue: "zh-CN");

// 检查 / 删除
bool exists = SaveManager.Instance.HasPref(PlayerSettings.Language);
SaveManager.Instance.DeletePref(PlayerSettings.Language);
```

新增 Key 时在 `PlayerSettings.cs` 中添加常量：

```csharp
public static class PlayerSettings
{
    public const string MusicOn     = "pref_audio_music_on";
    public const string MusicVolume = "pref_audio_music_vol";
    // ... 按模块分组，命名规范：pref_{模块}_{含义}
}
```

---

## 存档版本迁移

当游戏更新后修改了存档数据结构，通过 `dataVersion` + `OnMigrate` 平滑过渡：

```csharp
[Serializable]
public class PlayerData : SaveData
{
    // v1 字段
    public string nickname = "";
    public int    level    = 1;

    // v2 新增字段
    public long   lastLoginTime = 0L;

    // 将 dataVersion 升为 2
    public new int dataVersion = 2;

    protected override void OnMigrate(int fromVersion)
    {
        if (fromVersion < 2)
        {
            // 旧存档没有 lastLoginTime，补一个合理默认值
            lastLoginTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }
        // 未来 v3 时在这里继续加 if (fromVersion < 3) { ... }
    }
}
```

`SaveManager` 通过 `RunMigrationFrom` 在读取旧版本时调用 `OnMigrate`。回调抛出异常时记录 Error 和堆栈，
该文件按内容无效处理并标记待留存。主档迁移失败时仍会尝试备份。

---

## 安全机制

| 机制 | 说明 |
|------|------|
| **AES-128-CBC 加密** | Key 由主密钥种子 + `Salt` 经 SHA-256 派生（默认种子 = `deviceUniqueIdentifier`），防止直接阅读存档 |
| **HMAC-SHA256 完整性校验** | 用独立派生的 MAC Key 做 encrypt-then-MAC；读档常数时间校验，被篡改时拒绝加载并 fallback 到备份。只接受 `m=hmac256c` 这一种方案，其余标识（含无密钥的裸 SHA-256）一律拒绝——每多接受一种就多一条降级路径 |
| **归属绑定** | 认证头覆盖「方案 + 数据版本 + 账号 + 存档类型全名 + 槽位」。同设备密钥相同，但把存档文件拷到别的账号目录、别的槽位或别的存档类型上都会因认证头对不上而失效，无法整份冒用或用低价值档覆盖高价值档 |
| **可插拔密钥来源** | 主密钥种子由 `ISaveKeyProvider` 提供，默认 `DeviceSaveKeyProvider`（绑定设备）。上云/跨设备时注入账号或服务端下发密钥的实现即可 |
| **项目级域分隔 Salt** | `SaveManager.Instance.SetSaveSalt("com.yourcompany.yourgame")`，须早于第一次读写存档。**正式项目必设**——默认种子是设备 ID，同一台设备上两个 FrameworkBase 产品的种子完全相同，全靠 Salt 分开派生密钥；不设则沿用框架兜底值，兄弟产品会派生出同一把存档密钥 |
| **原子写入** | 先写 `.tmp` 再重命名，防止写到一半崩溃导致存档损坏 |
| **自动备份** | 正常写入前把旧主档备份为 `.sav.bak`，读取失败的主档跳过本次备份轮换 |

> **防作弊说明**：默认主密钥绑定设备 ID，不同设备的存档互不通用。
> HMAC 让本地篡改无法在不知 MAC Key 的情况下重算出合法完整性码，抬高了改档门槛；
> 但客户端密钥终究可被逆向提取，**重要数值（金币、等级）的最终校验必须在服务端完成**，客户端加密/签名只是防低门槛修改。

> ⚠️ **设备密钥失效边界（务必知悉）**：默认主密钥种子 = `SystemInfo.deviceUniqueIdentifier`。
> 该值在部分场景会**变化**——Android 应用重装或隐私重置、iOS 同厂商 App 全部卸载后重装等。
> 一旦设备标识改变，旧存档与用同一设备密钥加密的 `EncryptedPrefs` 将**全部无法解密**，
> 若主档与备份均因密钥变化而校验失败，`LoadWithStatusAsync<T>` 返回 `InvalidData`。留存原件无法代替原密钥。
> **重要进度必须托底到云存档**（见「跨设备 / 上云存档」注入服务端下发密钥），
> 不能只依赖本地存档。派生用的是单遍 `SHA-256`（对高熵设备种子够用）；若改注入**低熵/口令**
> 类密钥来源，务必换成 PBKDF2/Argon2 + 每档随机 salt，不要沿用当前单遍派生。

### 跨设备 / 上云存档

默认存档绑定设备，无法跨设备解密。若需跨设备，在**任何读写存档之前**（例如登录拿到服务端下发密钥后）注入自定义密钥来源：

```csharp
// 示例：用账号维度的稳定密钥（建议由服务端下发，勿用可公开推断的纯账号 ID）
SaveManager.Instance.SetSaveKeyProvider(new AccountSaveKeyProvider(serverIssuedKey));
```

> 注意：更换密钥来源会使此前用旧来源加密的存档无法解密，需配合迁移策略。

---

## 存档文件位置

```
Application.persistentDataPath/saves/
  u_<规约后的账号标识>/
    <类型名>_<类型全名短哈希>_<槽位>.sav                   ← 主档
    <类型名>_<类型全名短哈希>_<槽位>.sav.bak               ← 备份
    <类型名>_<类型全名短哈希>_<槽位>.sav.unreadable-1      ← 主档留存
    <类型名>_<类型全名短哈希>_<槽位>.sav.bak.unreadable-1  ← 备份留存
  u_guest/                                                ← 访客目录
```

各平台路径：

| 平台 | persistentDataPath |
|------|--------------------|
| Android | `/data/data/{包名}/files/` |
| iOS | `{沙盒}/Documents/` |
| Windows | `%AppData%\..\LocalLow\{Company}\{Product}\` |
| macOS | `~/Library/Application Support/{Company}/{Product}/` |

---

## 常见问题

### Q: `JsonUtility` 不支持 Dictionary，怎么存 Key-Value 数据？

用 `[Serializable]` 包装类或列表：

```csharp
[Serializable]
public class StringPair { public string key; public string value; }

[Serializable]
public class PlayerData : SaveData
{
    public List<StringPair> customFlags = new List<StringPair>();
}
```

### Q: 存档文件在设备上能被玩家直接修改吗？

AES 加密后文件是二进制密文，玩家无法直接编辑。HMAC-SHA256 完整性校验确保即使文件被修改也会被检测到并拒绝加载（回退到备份档）。

### Q: 如何在编辑器中查看/重置存档？

```csharp
// 编辑器快捷方式（可加到 MenuItem）
[MenuItem("Debug/Delete All Saves")]
static void ClearSaves() => SaveManager.Instance.DeleteAllSaves();

[MenuItem("Debug/Delete All Prefs")]
static void ClearPrefs() => SaveManager.Instance.DeleteAllPrefs();
```

或者直接删除 `Application.persistentDataPath/saves/` 目录。

---

## 相关文件

```
Packages/com.frameworkbase.core/Save/
  AesHelper.cs        ← AES-128-CBC 加解密（内部使用）
  SaveData.cs         ← 存档基类，重写 OnMigrate 处理版本迁移
  SaveLoadResult.cs   ← 只读结果与读档状态
  SaveManager.cs      ← 核心管理器，Save/Load/PlayerPrefs 统一入口
  PlayerSettings.cs   ← PlayerPrefs Key 常量表
```
