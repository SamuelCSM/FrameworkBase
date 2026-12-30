using Cysharp.Threading.Tasks;

namespace Framework.Save
{
    /// <summary>
    /// L1 存档服务接口，供调用方注入读写和删除能力。
    /// <para>
    /// 刻意不求全：账号目录切换（SetCurrentUser / ClearCurrentUser）是组合根在登录 /
    /// 登出编排里的职责、加密密钥注入是装配期配置，均只在具体类
    /// <see cref="SaveManager"/> 上；PlayerPrefs 包装属轻量偏好、不进存档抽象。
    /// </para>
    /// </summary>
    public interface ISaveService
    {
        /// <summary>在主线程发起写档，先留存读取失败的文件，再写入当前账号的指定槽位。</summary>
        /// <exception cref="System.IO.IOException">留存或写入失败，本次写档中止。</exception>
        /// <exception cref="System.UnauthorizedAccessException">没有留存或写入权限。</exception>
        UniTask SaveAsync<T>(T data, int slot = 0) where T : SaveData;

        /// <summary>在主线程发起读取，主档和备份均不可用时返回新实例。</summary>
        UniTask<T> LoadAsync<T>(int slot = 0) where T : SaveData, new();

        /// <summary>在主线程发起读取。记录失败文件供下次写入前留存，重试由调用方决定。</summary>
        /// <returns>数据和 <see cref="SaveLoadStatus"/>，无档或失败时数据为新实例。</returns>
        UniTask<SaveLoadResult<T>> LoadWithStatusAsync<T>(int slot = 0) where T : SaveData, new();

        /// <summary>删除指定类型和槽位的主档、备份及留存文件。</summary>
        void DeleteSave<T>(int slot = 0) where T : SaveData;

        /// <summary>清空当前账号的全部存档。</summary>
        void DeleteCurrentUserSaves();
    }
}
