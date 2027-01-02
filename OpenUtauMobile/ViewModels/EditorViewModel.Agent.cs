using System;
using System.Linq;
using Avalonia.Threading;
using OpenUtau.App.ViewModels.Assistant;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Agents;
using OpenUtau.Core.Ustx;
using ReactiveUI.Fody.Helpers;

namespace OpenUtauMobile.ViewModels;

public partial class EditorViewModel
{
    [Reactive] public AssistantSidebar? AgentSurface { get; private set; }
    [Reactive] public bool AgentOpen { get; private set; }
    [Reactive] public bool TrackingAgent { get; private set; }

    private AssistantContext EditorContext()
    {
        UProject? project = _loadedProject;
        if (_disposed || project == null || !ReferenceEquals(project, DocManager.Inst.Project)) return AssistantContext.Empty;
        UVoicePart? part = EditingVoicePart != null && project.parts.Contains(EditingVoicePart) ? EditingVoicePart : null;
        return new AssistantContext
        {
            Project = project, Part = part,
            SelectedTrack = SelectedParts.Count == 1 ? project.tracks.ElementAtOrDefault(SelectedParts[0].trackNo) : null,
            SelectedNotes = part == null ? [] : [.. PianoRollViewModel.SelectedNotes.Where(n => part.notes.Contains(n)).OrderBy(n => n.position)]
        };
    }

    private void ShowAgent(bool transcribe = false, bool attach = false)
    {
        if (_disposed || _loadedProject == null) return;
        if (AgentSurface == null)
        {
            var vm = new AssistantSidebarViewModel();
            var surface = new AssistantSidebar(vm) { ExtractPitchToTrackAsync = noteExtraction.RunPitchAsync };
            vm.Chat.RefreshContext = () => vm.UpdateContext(EditorContext());
            surface.CloseRequested += (_, _) => AgentOpen = false;
            surface.TrackingChanged += (_, _) => TrackingAgent = surface.IsTracking;
            surface.QuestionRequested += (_, _) => { if (!_disposed) AgentOpen = true; };
            AssistantToolRegistry.PartActivity += FollowAgentEdit;
            AgentSurface = surface;
        }
        var context = EditorContext();
        var model = AgentSurface.ViewModel;
        model.UpdateContext(context);
        model.Chat.RefreshModelStatus();
        if (transcribe)
        {
            model.IsTaskCenterOpen = false;
            model.SelectedTab = AssistantSidebarTab.Transcribe;
            if (EditingWavePart is { } audio && model.Transcribe.AudioPath != audio.FilePath)
                model.Transcribe.SetAudioPath(audio.FilePath);
        }
        if (attach)
        {
            model.SelectedTab = AssistantSidebarTab.Operate;
            model.IsTaskCenterOpen = false;
            model.Chat.AttachNotes(context);
        }
        AgentOpen = true;
    }

    /// <summary>在工具临时上下文退出后再移动卷帘，不能把追踪选区当成本轮下一次工具的目标。</summary>
    private void FollowAgentEdit(AssistantPartActivity activity)
    {
        if (!TrackingAgent || !AgentOpen || AgentSurface == null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || !TrackingAgent || !AgentOpen || AgentSurface == null || !ReferenceEquals(_loadedProject, activity.Project)
                || !activity.Project.parts.Contains(activity.Part) || DocManager.Inst.HasOpenUndoGroup ||
                activity.SessionId != null && activity.SessionId != AgentSurface.ViewModel.Chat.SessionId) return;
            if (EditingVoicePart != activity.Part) ReplaceSelectedParts([activity.Part]);
            if (activity.IsEdit && activity.Notes.Count > 0)
            {
                PianoRollViewModel.SelectedNotes.Clear();
                PianoRollViewModel.SelectedNotes.AddRange(activity.Notes.Where(n => activity.Part.notes.Contains(n)));
            }
            if (!IsPlaying && activity.Tick is int tick)
                DocManager.Inst.ExecuteCmd(new SeekPlayPosTickNotification(Math.Max(0, activity.Part.position + tick)));
            AgentSurface.UpdateContext(EditorContext());
        });
    }

    private void ReleaseAgent()
    {
        if (AgentSurface == null) return;
        AssistantToolRegistry.PartActivity -= FollowAgentEdit;
        AgentSurface.DisposeSession();
        SubAgentManager.Shared.CancelAll();
        if (ReferenceEquals(AssistantToolRegistry.Context?.Project, _loadedProject)) AssistantToolRegistry.Context = null;
        AgentOpen = false;
        AgentSurface = null;
    }
}
