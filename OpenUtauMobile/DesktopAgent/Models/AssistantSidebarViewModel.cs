using OpenUtau.Core.Assistant;
using ReactiveUI;

namespace OpenUtau.App.ViewModels.Assistant {
    /// <summary>侧边栏的内容区。</summary>
    public enum AssistantSidebarTab {
        /// <summary>自然语言操作软件。</summary>
        Operate,
        /// <summary>RMVPE 扒谱。</summary>
        Transcribe,
    }

    /// <summary>
    /// 侧边栏根 ViewModel：管理页面和任务中心，并把上下文统一发给需要的页面。
    /// 主窗口只跟这个对象打交道（<see cref="UpdateContext"/> / 输入框聚焦）。
    /// </summary>
    public sealed class AssistantSidebarViewModel : ViewModelBase {
        bool taskCenterOpen;
        public bool IsTaskCenterOpen { get => taskCenterOpen; set => this.RaiseAndSetIfChanged(ref taskCenterOpen, value); }
        AssistantSidebarTab selectedTab = AssistantSidebarTab.Operate;

        public AssistantSidebarViewModel() : this(new AssistantChatViewModel()) { }
        public AssistantSidebarViewModel(AssistantChatViewModel chat) {
            Chat = chat;
            Agents = new AssistantAgentsViewModel();
            Transcribe = new AssistantTranscribeViewModel();
        }

        public AssistantChatViewModel Chat { get; }

        public AssistantAgentsViewModel Agents { get; }

        public AssistantTranscribeViewModel Transcribe { get; }

        public AssistantSidebarTab SelectedTab {
            get => selectedTab;
            set {
                if (selectedTab == value) {
                    return;
                }
                selectedTab = value;
                this.RaisePropertyChanged();
                this.RaisePropertyChanged(nameof(IsOperateTab));
                this.RaisePropertyChanged(nameof(IsTranscribeTab));
            }
        }

        public bool IsOperateTab {
            get => SelectedTab == AssistantSidebarTab.Operate;
            set {
                if (value) {
                    SelectedTab = AssistantSidebarTab.Operate;
                }
            }
        }

        public bool IsTranscribeTab {
            get => SelectedTab == AssistantSidebarTab.Transcribe;
            set {
                if (value) {
                    SelectedTab = AssistantSidebarTab.Transcribe;
                }
            }
        }

        /// <summary>
        /// 刷新当前编辑器上下文（工程 / 片段 / 选中音符）。主窗口在打开侧栏、
        /// 切换片段、选择变化时调用；「操作」页会把它同步给工具层。
        /// </summary>
        public void UpdateContext(AssistantContext context) {
            Chat.UpdateContext(context);
            Transcribe.UpdateContext(context);
        }
    }
}
