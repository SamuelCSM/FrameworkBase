namespace Framework.Save
{
    /// <summary>
    /// L1 本地存档的读取结果分类。主档优先，备份可用时也算读取成功。
    /// 两份都未读成功时，只要任一份发生 IO 异常就返回 <see cref="IoError"/>，其次为内容无效，最后才是无档。
    /// </summary>
    public enum SaveLoadStatus
    {
        /// <summary>主档和备份都不存在。</summary>
        NotFound,

        /// <summary>主档可用，未尝试读取备份。</summary>
        LoadedPrimary,

        /// <summary>主档缺失或不可用，数据来自备份。</summary>
        LoadedBackup,

        /// <summary>文件读取暂时失败，调用方可稍后重试。</summary>
        IoError,

        /// <summary>封包解析、校验、解密、数据解析或版本迁移失败。</summary>
        InvalidData
    }

    /// <summary>L1 本地存档的只读结果，供调用方区分数据来源和默认实例的产生原因。</summary>
    /// <typeparam name="T">本次请求的存档类型。</typeparam>
    public readonly struct SaveLoadResult<T> where T : SaveData
    {
        /// <summary>读取成功时为迁移后的数据，无档或失败时为新建的默认实例。</summary>
        public T Data { get; }

        /// <summary>使用数据前检查此状态，决定是否需要重试。</summary>
        public SaveLoadStatus Status { get; }

        /// <summary>由 <see cref="SaveManager"/> 在读档结束时封装数据及其来源。</summary>
        internal SaveLoadResult(T data, SaveLoadStatus status)
        {
            Data = data;
            Status = status;
        }
    }
}
