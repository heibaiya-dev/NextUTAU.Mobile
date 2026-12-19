namespace OpenUtauMobile.Storage;

/// <summary>
/// 外部存储权限接口，主要面向 Android
/// </summary>
public interface IExternalStorageService
{
    /// <summary>即时读取系统授权状态，不缓存权限结果。</summary>
    bool HasAccess { get; }

    /// <summary>用户确认后发起申请，等待权限回调或从系统设置返回。</summary>
    System.Threading.Tasks.Task<bool> RequestAccessAsync();
}
