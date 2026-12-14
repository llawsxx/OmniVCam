using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace OmniVCamController
{
    public sealed partial class MainForm
    {
        private long interactiveQueueSequence;
        private long interactiveManualQueueOrder;
        private Task interactiveQueueEditTask;
        private readonly List<InteractiveTriggerRequest> interactivePausedProjects = new List<InteractiveTriggerRequest>();
        private long interactivePauseUntil;
        private const int DefaultInteractivePauseSeconds = 30;
        private const int MaximumInteractivePauseSeconds = 86400;
        private int interactivePauseSeconds = DefaultInteractivePauseSeconds;
        private InteractiveHotkey interactivePauseHotkey;

        private void PauseInteractiveTriggers(int seconds)
        {
            bool starting = interactivePauseUntil == 0;
            interactivePauseUntil = Stopwatch.GetTimestamp() + seconds * Stopwatch.Frequency;
            AppendInteractiveLog(TF("InteractivePauseStarted", seconds));
            interactiveForm?.RefreshInteractivePause();
            if (starting) interactiveQueueEditTask = PauseInteractiveQueueAsync(interactiveQueueEditTask, interactiveTriggerCancellationVersion);
        }

        private bool IsPausedInteractiveProject(InteractiveTriggerRequest request)
        {
            return interactivePauseUntil != 0 && request?.IsProjectInvocation == true && request != interactiveCurrent?.QueueRequest;
        }

        private bool HoldInteractiveProject(InteractiveTriggerRequest request)
        {
            if (!IsPausedInteractiveProject(request)) return false;
            if (!IsStaleInteractiveGroupRequest(request) && !interactivePausedProjects.Contains(request))
                interactivePausedProjects.Add(request);
            return true;
        }

        private void HoldUnsentInteractiveProjects()
        {
            var pending = interactivePending?.QueueRequest;
            var waiting = new HashSet<InteractiveTriggerRequest>(interactiveQueue.Select(entry => entry.QueueRequest).Concat(interactiveTriggerRequests)
                .Where(request => request != pending && IsPausedInteractiveProject(request)));
            if (waiting.Count == 0) return;
            foreach (var request in waiting) HoldInteractiveProject(request);
            var entries = interactiveQueue.Where(entry => !waiting.Contains(entry.QueueRequest)).ToList();
            var requests = interactiveTriggerRequests.Where(request => !waiting.Contains(request)).ToList();
            interactiveQueue.Clear();
            foreach (var entry in entries) interactiveQueue.Enqueue(entry);
            interactiveTriggerRequests.Clear();
            foreach (var request in requests) interactiveTriggerRequests.Enqueue(request);
            if (waiting.Contains(interactiveProtectedHandoff?.Request)) CancelInteractiveProtectedHandoff();
            interactiveStatusRevision++;
            interactiveForm?.RefreshRuntime();
        }

        private async Task PauseInteractiveQueueAsync(Task previous, int cancellationVersion)
        {
            if (previous != null) await previous;
            await WaitForInteractiveNextQueueAsync();
            if (cancellationVersion != interactiveTriggerCancellationVersion || interactivePauseUntil == 0) return;
            HoldUnsentInteractiveProjects();
            var pending = interactivePending;
            if (!IsPausedInteractiveProject(pending?.QueueRequest)) return;

            int version = interactiveRuntimeVersion;
            int revision = interactiveStatusRevision;
            int generation = commandClient.Generation;
            string status = await SendRawCommandAsync("STATUS");
            if (generation != commandClient.Generation || !await ReconcileInteractiveBackendStatusAsync(status, version, revision, false)) return;
            if (interactivePending == pending && IsPausedInteractiveProject(pending.QueueRequest))
                await WithdrawInteractiveProjectAsync(ParseStatusLong(status, "actual_frame_id="));
            else if (interactiveCurrent == pending)
                await EnsureInteractiveNextQueuedAsync();
        }

        private async Task<bool> ClearInteractiveLookaheadAsync(long anchor)
        {
            if (anchor <= 0) return false;
            string command = "PLAY_NEXT_CLEAR " + anchor.ToString(System.Globalization.CultureInfo.InvariantCulture);
            string reply = await SendRawCommandAsync(command);
            AppendInteractiveLog("> " + command + Environment.NewLine + "< " + reply);
            return reply != null && reply.StartsWith("OK", StringComparison.OrdinalIgnoreCase);
        }

        private async Task WithdrawInteractiveProjectAsync(long anchor)
        {
            var pending = interactivePending;
            int version = interactiveRuntimeVersion;
            bool cleared = await ClearInteractiveLookaheadAsync(anchor);
            if (version != interactiveRuntimeVersion || pending != interactivePending) return;
            if (!cleared)
            {
                AppendInteractiveLog(T("InteractiveQueueEditFailed"));
                return;
            }
            pending.MinimumBackendFrameId = Math.Max(pending.MinimumBackendFrameId, Math.Max(interactiveObservedBackendFrameId, Math.Max(anchor, pending.BackendFrameId)));
            pending.BackendFrameId = 0;
            pending.ReplaceAfterFrameId = 0;
            pending.RequiresOutputConfirmation = false;
            interactivePending = null;
            interactivePendingSource = string.Empty;
            PrependInteractiveEntry(pending);
            HoldUnsentInteractiveProjects();
            await EnsureInteractiveNextQueuedAsync();
        }

        private async Task ResumeInteractiveTriggers()
        {
            long deadline = interactivePauseUntil;
            if (deadline == 0) return;
            await WaitForInteractiveQueueEditsAsync();
            if (deadline != interactivePauseUntil) return;
            HoldUnsentInteractiveProjects();
            interactivePauseUntil = 0;
            var projects = OrderInteractiveRequests(interactivePausedProjects).ToList();
            interactivePausedProjects.Clear();
            AppendInteractiveLog(T("InteractivePauseEnded"));
            if (projects.Count == 0)
            {
                interactiveForm?.RefreshInteractivePause();
                return;
            }
            foreach (var project in projects.Skip(1)) project.Immediate = false;
            EnqueueInteractiveProjects(projects);
        }

        private void BindInteractiveQueueRequest(InteractiveTriggerRequest request, InteractiveRouteItem route)
        {
            // A combo extends the invocation already playing, including its original outro.
            if (request.ComboRun != null)
            {
                foreach (var entry in request.Entries) entry.QueueRequest = request.ComboRun.QueueRequest;
                return;
            }
            request.IsProjectInvocation = true;
            request.Priority = route.Priority;
            request.QueueSequence = ++interactiveQueueSequence;
            foreach (var entry in request.Entries)
            {
                entry.QueueRequest = request;
                if (entry.GroupLoop != null) entry.GroupLoop.QueueRequest = request;
                if (entry.PhaseRun == null) continue;
                entry.PhaseRun.QueueRequest = request;
                if (entry.PhaseRun.Outro != null) entry.PhaseRun.Outro.QueueRequest = request;
            }
        }

        private static IEnumerable<InteractiveTriggerRequest> OrderInteractiveRequests(IEnumerable<InteractiveTriggerRequest> requests)
        {
            return requests.OrderByDescending(request => request.ManualQueueOrder)
                .ThenByDescending(request => request.Priority).ThenBy(request => request.QueueSequence);
        }

        private void SortInteractiveTriggerQueue()
        {
            // Group transitions, defaults and combo extensions remain dispatch barriers.
            var ordered = new List<InteractiveTriggerRequest>();
            var segment = new List<InteractiveTriggerRequest>();
            foreach (var request in interactiveTriggerRequests)
            {
                if (!request.IsProjectInvocation || segment.Count > 0 &&
                    (segment[0].ProjectGroupVersion != request.ProjectGroupVersion || segment[0].ProjectGroupId != request.ProjectGroupId))
                {
                    ordered.AddRange(OrderInteractiveRequests(segment)); segment.Clear();
                }
                if (request.IsProjectInvocation) segment.Add(request);
                else ordered.Add(request);
            }
            ordered.AddRange(OrderInteractiveRequests(segment));
            interactiveTriggerRequests.Clear();
            foreach (var request in ordered) interactiveTriggerRequests.Enqueue(request);
        }

        private List<InteractiveTriggerRequest> InteractiveWaitingProjects()
        {
            var current = interactiveCurrent?.QueueRequest;
            var entries = new List<InteractivePlaybackEntry>();
            if (interactivePending != null) entries.Add(interactivePending);
            entries.AddRange(interactiveQueue);
            return entries.Select(entry => entry.QueueRequest).Concat(interactiveTriggerRequests).Concat(OrderInteractiveRequests(interactivePausedProjects))
                .Where(request => request != null && request.IsProjectInvocation && request != current)
                .Distinct().ToList();
        }

        private void RemoveInteractiveTriggerRequest(InteractiveTriggerRequest removed)
        {
            var retained = interactiveTriggerRequests.Where(request => request != removed).ToList();
            interactiveTriggerRequests.Clear();
            foreach (var request in retained) interactiveTriggerRequests.Enqueue(request);
        }

        private void ExchangeInteractiveProtectedDestination()
        {
            var handoff = interactiveProtectedHandoff;
            if (handoff == null || !handoff.Request.IsProjectInvocation || handoff.Request == interactiveCurrent?.QueueRequest) return;
            var original = handoff.Request;
            // Do not move a project across a pending group/default transition.
            var candidates = interactiveTriggerRequests.TakeWhile(request => request.IsProjectInvocation &&
                request.ProjectGroupVersion == original.ProjectGroupVersion && request.ProjectGroupId == original.ProjectGroupId).ToList();
            var first = OrderInteractiveRequests(candidates.Concat(new[] { original })).First();
            if (first == original) return;
            RemoveInteractiveTriggerRequest(first);
            // Preserve a replacement boundary prepared before the priority winner was known.
            if (handoff.FirstEntry.RequiresOutputConfirmation)
                MarkInteractivePhasedReplacement(first.Entries[0], handoff.FirstEntry);
            foreach (var entry in original.Entries)
            {
                entry.MinimumBackendFrameId = Math.Max(entry.MinimumBackendFrameId, entry.BackendFrameId);
                entry.BackendFrameId = 0;
            }
            interactiveTriggerRequests.Enqueue(original);
            SortInteractiveTriggerQueue();
            var staged = interactiveQueue.ToList();
            int position = staged.FindIndex(entry => entry.QueueRequest == original);
            staged.RemoveAll(entry => entry.QueueRequest == original);
            // A prefetched first entry belongs to the displaced request as well.
            if (position < 0) position = 0;
            staged.InsertRange(Math.Min(position, staged.Count), first.Entries);
            interactiveQueue.Clear();
            foreach (var entry in staged) interactiveQueue.Enqueue(entry);
            handoff.Request = first;
            handoff.FirstEntry = first.Entries[0];
        }

        private void ReorderInteractiveStagedQueue()
        {
            var oldPending = interactivePending;
            var staged = new List<InteractivePlaybackEntry>();
            if (oldPending != null) staged.Add(oldPending);
            staged.AddRange(interactiveQueue);
            var ordered = new List<InteractivePlaybackEntry>();
            var segment = new List<InteractivePlaybackEntry>();
            var current = interactiveCurrent?.QueueRequest;
            Action flush = () =>
            {
                var requests = OrderInteractiveRequests(segment.Select(entry => entry.QueueRequest).Distinct());
                foreach (var request in requests) ordered.AddRange(segment.Where(entry => entry.QueueRequest == request));
                segment.Clear();
            };
            foreach (var entry in staged)
            {
                var request = entry.QueueRequest;
                if (request == null || !request.IsProjectInvocation || request == current ||
                    segment.Count > 0 && (segment[0].QueueRequest.ProjectGroupVersion != request.ProjectGroupVersion ||
                        segment[0].QueueRequest.ProjectGroupId != request.ProjectGroupId)) flush();
                if (request == null || !request.IsProjectInvocation || request == current) ordered.Add(entry);
                else segment.Add(entry);
            }
            flush();
            interactiveQueue.Clear();
            bool keepPending = oldPending != null && ordered.Count > 0 && ordered[0] == oldPending;
            if (keepPending) ordered.RemoveAt(0);
            else if (oldPending != null)
            {
                interactivePending = null;
                interactivePendingSource = string.Empty;
                if (ordered.Count > 0) MarkInteractiveQueueReplacement(ordered[0], oldPending);
                oldPending.MinimumBackendFrameId = Math.Max(oldPending.MinimumBackendFrameId, oldPending.BackendFrameId);
                oldPending.BackendFrameId = 0;
                interactiveStatusRevision++;
            }
            foreach (var entry in ordered) interactiveQueue.Enqueue(entry);
        }

        private void MarkInteractiveQueueReplacement(InteractivePlaybackEntry next, InteractivePlaybackEntry discarded)
        {
            next.RequiresOutputConfirmation = true;
            next.BackendFrameId = 0;
            next.ReplaceAfterFrameId = interactiveCurrent?.BackendFrameId ?? 0;
            next.MinimumBackendFrameId = Math.Max(next.MinimumBackendFrameId,
                Math.Max(interactiveObservedBackendFrameId, Math.Max(discarded.MinimumBackendFrameId,
                    Math.Max(discarded.BackendFrameId, interactiveCurrent?.BackendFrameId ?? 0))));
        }

        private async Task WaitForInteractiveQueueEditsAsync()
        {
            while (interactiveQueueEditTask != null && !interactiveQueueEditTask.IsCompleted)
                await interactiveQueueEditTask;
        }

        private bool EditHeldInteractiveProject(InteractiveTriggerRequest selected, bool remove)
        {
            if (selected == null || !interactivePausedProjects.Contains(selected)) return false;
            if (remove) interactivePausedProjects.Remove(selected);
            else selected.ManualQueueOrder = ++interactiveManualQueueOrder;
            AppendInteractiveLog(T(remove ? "InteractiveQueueRemoved" : "InteractiveQueuePromoted") + selected.RouteName);
            interactiveForm?.RefreshRuntime();
            return true;
        }

        private Task ScheduleInteractiveQueueEdit(InteractiveTriggerRequest selected, bool remove)
        {
            if (EditHeldInteractiveProject(selected, remove)) return Task.CompletedTask;
            var previous = interactiveQueueEditTask;
            int version = interactiveRuntimeVersion;
            interactiveQueueEditTask = EditInteractiveQueueAsync(previous, selected, remove, version);
            return interactiveQueueEditTask;
        }

        private async Task EditInteractiveQueueAsync(Task previous, InteractiveTriggerRequest selected, bool remove, int version)
        {
            if (previous != null) await previous;
            await WaitForInteractiveNextQueueAsync();
            if (version != interactiveRuntimeVersion || !interactiveWindowOpen) return;
            if (EditHeldInteractiveProject(selected, remove)) return;
            // A fresh output snapshot prevents editing a destination that has already started.
            if (interactiveCurrent != null && (selected != null || interactiveProtectedHandoff?.Request.IsProjectInvocation == true))
            {
                if (!await VerifyInteractivePlaybackAsync()) return;
                if (version != interactiveRuntimeVersion) return;
            }
            if (selected != null && !InteractiveWaitingProjects().Contains(selected)) return;
            var discarded = interactivePending;
            if (discarded != null && (interactiveCurrent?.BackendFrameId ?? 0) <= 0)
            {
                AppendInteractiveLog(T("InteractiveQueueEditFailed"));
                return;
            }
            var oldQueue = interactiveQueue.ToList();
            var oldRequests = interactiveTriggerRequests.ToList();
            var oldSource = interactivePendingSource;
            var oldHandoff = interactiveProtectedHandoff;
            var oldDestinationRequest = oldHandoff?.Request;
            var oldFirstEntry = oldHandoff?.FirstEntry;
            long oldPendingId = discarded?.BackendFrameId ?? 0;
            long oldPendingMinimum = discarded?.MinimumBackendFrameId ?? 0;
            long oldPendingAnchor = discarded?.ReplaceAfterFrameId ?? 0;
            bool oldPendingConfirmation = discarded?.RequiresOutputConfirmation ?? false;
            long oldManualOrder = selected?.ManualQueueOrder ?? 0;
            bool cancelHandoff = false;
            Action restore = () =>
            {
                // A trigger received while the backend reply was delayed must survive rollback.
                var added = interactiveTriggerRequests.Where(request => !oldRequests.Contains(request) && request != oldDestinationRequest).ToList();
                interactiveTriggerRequests.Clear();
                foreach (var request in oldRequests.Concat(added).Distinct()) interactiveTriggerRequests.Enqueue(request);
                interactiveQueue.Clear();
                foreach (var entry in oldQueue) interactiveQueue.Enqueue(entry);
                interactivePending = discarded;
                interactivePendingSource = oldSource;
                if (discarded != null)
                {
                    discarded.BackendFrameId = oldPendingId;
                    discarded.MinimumBackendFrameId = oldPendingMinimum;
                    discarded.ReplaceAfterFrameId = oldPendingAnchor;
                    discarded.RequiresOutputConfirmation = oldPendingConfirmation;
                }
                if (selected != null) selected.ManualQueueOrder = oldManualOrder;
                interactiveProtectedHandoff = oldHandoff;
                if (oldHandoff != null)
                {
                    oldHandoff.Request = oldDestinationRequest;
                    oldHandoff.FirstEntry = oldFirstEntry;
                }
                interactiveStatusRevision++;
                MarkInteractivePlaybackMismatch();
                AppendInteractiveLog(T("InteractiveQueueEditFailed"));
                interactiveForm?.RefreshRuntime();
            };
            if (selected != null && remove)
            {
                RemoveInteractiveTriggerRequest(selected);
                var retained = interactiveQueue.Where(entry => entry.QueueRequest != selected).ToList();
                interactiveQueue.Clear();
                foreach (var entry in retained) interactiveQueue.Enqueue(entry);
                if (interactivePending?.QueueRequest == selected)
                {
                    interactivePending = null;
                    interactivePendingSource = string.Empty;
                }
                cancelHandoff = interactiveProtectedHandoff?.Request == selected;
                if (cancelHandoff) interactiveProtectedHandoff = null;
            }
            else
            {
                if (selected != null) selected.ManualQueueOrder = ++interactiveManualQueueOrder;
                SortInteractiveTriggerQueue();
                // Remove the old staged destination before exchanging it with a waiting trigger.
                var oldDestination = interactiveProtectedHandoff?.Request;
                ExchangeInteractiveProtectedDestination();
                if (oldDestination != null && interactiveProtectedHandoff?.Request != oldDestination &&
                    interactivePending?.QueueRequest == oldDestination)
                {
                    interactivePending = null;
                    interactivePendingSource = string.Empty;
                }
            }
            ReorderInteractiveStagedQueue();
            if (discarded != null && interactivePending != discarded)
            {
                QueueInteractivePhasedContinuation();
                QueueInteractiveGroupContinuation();
                QueueInteractiveGroupDefaultIfNeeded();
                if (interactiveQueue.Count > 0) MarkInteractiveQueueReplacement(interactiveQueue.Peek(), discarded);
                else
                {
                    long anchor = interactiveCurrent?.BackendFrameId ?? 0;
                    bool cleared = await ClearInteractiveLookaheadAsync(anchor);
                    if (version != interactiveRuntimeVersion) return;
                    if (!cleared)
                    {
                        restore();
                        return;
                    }
                }
            }
            interactiveStatusRevision++;
            await EnsureInteractiveNextQueuedAsync();
            if (version != interactiveRuntimeVersion) return;
            if (discarded != null && interactivePending == null && interactiveQueue.Count > 0)
            {
                restore();
                return;
            }
            if (cancelHandoff) oldHandoff.Completion.TrySetResult(false);
            if (!processingInteractiveTriggers && interactiveTriggerRequests.Count > 0) _ = ProcessInteractiveTriggerRequestsAsync();
            if (selected != null) AppendInteractiveLog(T(remove ? "InteractiveQueueRemoved" : "InteractiveQueuePromoted") + selected.RouteName);
            interactiveForm?.RefreshRuntime();
        }

        private sealed partial class InteractivePlaybackForm
        {
            private const int PauseHotkeyId = 0x5000;
            private bool pauseHotkeyRegistered;
            private Button pauseHotkeyButton;
            private readonly Timer pauseTimer = new Timer { Interval = 200 };
            private readonly NumericUpDown pauseSeconds = new NumericUpDown { Minimum = 1, Maximum = MaximumInteractivePauseSeconds, Value = DefaultInteractivePauseSeconds, Width = 72 };
            private Button pauseButton;
            private Button resumeButton;

            private void AddInteractivePauseControls(FlowLayoutPanel header)
            {
                var controls = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(12, 0, 0, 0) };
                controls.Controls.Add(new Label { Text = T("InteractivePauseSeconds"), AutoSize = true, Padding = new Padding(0, 6, 0, 0) });
                pauseSeconds.ValueChanged += (_, __) => owner.interactivePauseSeconds = (int)pauseSeconds.Value;
                controls.Controls.Add(pauseSeconds);
                pauseButton = MakeButton(T("InteractivePauseTriggers"), (_, __) => StartInteractivePause());
                controls.Controls.Add(pauseButton);
                resumeButton = MakeButton(TF("InteractiveResumeTriggers", pauseSeconds.Maximum), async (_, __) => await owner.ResumeInteractiveTriggers());
                resumeButton.MinimumSize = resumeButton.GetPreferredSize(Size.Empty);
                resumeButton.Text = T("InteractiveResumeNow");
                resumeButton.Enabled = false;
                controls.Controls.Add(resumeButton);
                pauseHotkeyButton = MakeButton(T("InteractivePauseHotkey"), (_, __) => EditPauseHotkey());
                controls.Controls.Add(pauseHotkeyButton);
                header.Controls.Add(controls);
                pauseTimer.Tick += async (_, __) =>
                {
                    if (Stopwatch.GetTimestamp() >= owner.interactivePauseUntil) await owner.ResumeInteractiveTriggers();
                    else RefreshInteractivePause();
                };
                Disposed += (_, __) => pauseTimer.Dispose();
            }

            private void StartInteractivePause()
            {
                owner.PauseInteractiveTriggers((int)pauseSeconds.Value);
            }

            private void RegisterPauseHotkey()
            {
                var hotkey = owner.interactivePauseHotkey;
                if (hotkey == null || hotkey.KeyCode == Keys.None) return;
                pauseHotkeyRegistered = RegisterHotKey(Handle, PauseHotkeyId, (uint)hotkey.Modifiers | 0x4000, (uint)hotkey.KeyCode);
                if (!pauseHotkeyRegistered)
                    AppendOperation(T("InteractiveHotkeyRegisterFailed") + FormatHotkey(hotkey) + " - " + T("InteractivePauseTriggers"));
            }

            private void EditPauseHotkey()
            {
                using (var dialog = new Form { Text = T("InteractivePauseHotkey"), ShowIcon = false, StartPosition = FormStartPosition.CenterParent,
                    FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, ClientSize = new Size(500, 158) })
                {
                    var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), FlowDirection = FlowDirection.TopDown, WrapContents = false };
                    var hotkeyBox = new HotkeyTextBox { Value = owner.interactivePauseHotkey?.Clone(), Width = 460 };
                    panel.Controls.Add(new Label { Text = T("InteractivePauseHotkeyHint"), AutoSize = true, MaximumSize = new Size(460, 0), Margin = new Padding(3, 3, 3, 10) });
                    panel.Controls.Add(hotkeyBox);
                    var buttons = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(3, 12, 3, 3) };
                    var ok = MakeButton(T("InteractiveOk"), (_, __) =>
                    {
                        if (owner.InteractiveControlHotkeyConflict(hotkeyBox.Value, owner.interactiveGroupSwitchHotkey))
                        {
                            MessageBox.Show(dialog, T("InteractiveGroupHotkeyConflict"));
                            hotkeyBox.Focus();
                            return;
                        }
                        dialog.DialogResult = DialogResult.OK;
                    });
                    var cancel = MakeButton(T("Cancel"), (_, __) => dialog.DialogResult = DialogResult.Cancel);
                    buttons.Controls.Add(ok); buttons.Controls.Add(cancel); panel.Controls.Add(buttons);
                    dialog.Controls.Add(panel); dialog.AcceptButton = ok; dialog.CancelButton = cancel;
                    UnregisterRouteHotkeys();
                    try
                    {
                        if (dialog.ShowDialog(this) != DialogResult.OK) return;
                        owner.interactivePauseHotkey = hotkeyBox.Value;
                        owner.SaveActiveConnectionState();
                        RefreshPauseHotkeyButton();
                    }
                    finally { RegisterRouteHotkeys(); }
                }
            }

            private void RefreshPauseHotkeyButton()
            {
                string hotkey = FormatHotkey(owner.interactivePauseHotkey);
                pauseHotkeyButton.Text = T("InteractivePauseHotkey") + (hotkey.Length > 0 ? "  [" + hotkey + "]" : string.Empty);
            }

            public void RefreshInteractivePause()
            {
                if (IsDisposed) return;
                bool paused = owner.interactivePauseUntil != 0;
                pauseTimer.Enabled = paused;
                resumeButton.Enabled = paused;
                double remaining = (owner.interactivePauseUntil - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency;
                resumeButton.Text = paused ? TF("InteractiveResumeTriggers", Math.Max(0, Math.Ceiling(remaining))) : T("InteractiveResumeNow");
            }

            private Control BuildInteractiveQueuePanel()
            {
                var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
                panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
                bar.Controls.Add(new Label { Text = T("InteractiveQueuePanel"), AutoSize = true, Font = new Font(Font, FontStyle.Bold), Padding = new Padding(0, 5, 8, 0) });
                bar.Controls.Add(MakeButton(T("InteractiveQueueRemove"), async (_, __) => await EditSelectedQueueProject(true)));
                bar.Controls.Add(MakeButton(T("InteractiveQueuePromote"), async (_, __) => await EditSelectedQueueProject(false)));
                panel.Controls.Add(bar, 0, 0);
                panel.Controls.Add(new Label { Text = T("InteractiveQueueHint"), Dock = DockStyle.Fill, AutoSize = true }, 0, 1);
                ConfigureList(queueView);
                queueView.MultiSelect = true;
                queueView.Columns.Add(T("InteractiveQueueState"), 110);
                queueView.Columns.Add(T("InteractiveProject"), 210);
                queueView.Columns.Add(T("InteractivePriority"), 70);
                queueView.Columns.Add(T("InteractiveCombinations"), 330);
                panel.Controls.Add(queueView, 0, 2);
                return panel;
            }

            private async Task EditSelectedQueueProject(bool remove)
            {
                var selected = queueView.SelectedItems.Cast<ListViewItem>().Select(row => row.Tag as InteractiveTriggerRequest)
                    .Where(request => request != null).Distinct().ToList();
                // Reverse promotions so a multiselection retains its visible relative order.
                if (!remove) selected.Reverse();
                foreach (var request in selected) await owner.ScheduleInteractiveQueueEdit(request, remove);
            }

            private void RefreshInteractiveQueueView()
            {
                var selected = queueView.SelectedItems.Cast<ListViewItem>().Select(row => row.Tag).ToList();
                int top = queueView.IsHandleCreated && queueView.TopItem != null ? queueView.TopItem.Index : 0;
                var rows = new List<ListViewItem>();
                queueView.AccessibleDescription = owner.DescribeInteractiveQueue();
                queueView.BeginUpdate();
                try
                {
                    Action<string, string, InteractiveTriggerRequest, string> add = (state, title, request, details) =>
                    {
                        var row = new ListViewItem(state);
                        row.SubItems.Add(title); row.SubItems.Add(request == null ? string.Empty : request.Priority.ToString());
                        row.SubItems.Add(details); row.Tag = request;
                        if (request == null) row.ForeColor = SystemColors.GrayText;
                        rows.Add(row);
                    };
                    if (owner.interactiveCurrent != null)
                        add(T(owner.interactiveNeedsStatusCheck ? "InteractiveVerifyingPlayback" : "InteractivePlaying"),
                            owner.interactiveCurrent.QueueRequest?.RouteName ?? owner.interactiveCurrent.Title, null, FormatInteractiveEntry(owner.interactiveCurrent));
                    var seen = new HashSet<InteractiveTriggerRequest>();
                    var current = owner.interactiveCurrent?.QueueRequest;
                    Action<InteractivePlaybackEntry, string> addEntry = (entry, state) =>
                    {
                        var request = entry.QueueRequest;
                        if (request != null && (request == current || !seen.Add(request))) return;
                        add(state, request?.RouteName ?? entry.Title, request,
                            request == null ? FormatInteractiveEntry(entry) : string.Join(" → ", request.Entries.Select(FormatInteractiveEntry)));
                    };
                    if (owner.interactivePending != null) addEntry(owner.interactivePending, T("InteractiveNext"));
                    foreach (var entry in owner.interactiveQueue) addEntry(entry, T("InteractivePendingAction"));
                    foreach (var request in owner.interactiveTriggerRequests)
                        if (request.IsProjectInvocation && seen.Add(request))
                            add(T("InteractivePendingAction"), request.RouteName, request, string.Join(" → ", request.Entries.Select(FormatInteractiveEntry)));
                    foreach (var request in OrderInteractiveRequests(owner.interactivePausedProjects))
                        add(T("InteractiveHeld"), request.RouteName, request, string.Join(" → ", request.Entries.Select(FormatInteractiveEntry)));
                    if (rows.Count == 0) add(T("InteractiveQueueEmpty"), string.Empty, null, string.Empty);
                    bool unchanged = rows.Count == queueView.Items.Count && rows.Select((row, index) =>
                        ReferenceEquals(row.Tag, queueView.Items[index].Tag) &&
                        row.SubItems.Cast<ListViewItem.ListViewSubItem>().Select(cell => cell.Text).SequenceEqual(
                            queueView.Items[index].SubItems.Cast<ListViewItem.ListViewSubItem>().Select(cell => cell.Text))).All(equal => equal);
                    if (unchanged) return;
                    queueView.Items.Clear();
                    foreach (var row in rows)
                    {
                        queueView.Items.Add(row);
                        row.Selected = row.Tag != null && selected.Contains(row.Tag);
                    }
                    if (queueView.IsHandleCreated && queueView.Items.Count > 0)
                        queueView.TopItem = queueView.Items[Math.Min(top, queueView.Items.Count - 1)];
                }
                finally { queueView.EndUpdate(); }
            }
        }
    }
}
