using System;

namespace OpenUtauMobile.Services.Platform;

/// <summary>一次音符提取任务的后台通知，空百分比表示正在加载音频或模型。</summary>
public interface IExtractionProgress : IDisposable
{
    /// <summary>从工作线程或界面线程报告当前阶段和进度。</summary>
    void Report(string stage, double? percent);
}
