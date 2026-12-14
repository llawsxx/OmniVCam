using System;
using System.Collections;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml.Linq;

internal static partial class InteractivePlaybackChecks
{
    private static object QueueProject(string name, int priority, params object[] entries)
    {
        var route = New("InteractiveRouteItem"); Set(route, "Name", name); Set(route, "Priority", priority);
        var request = ProtectedRequest(entries); Set(request, "RouteName", name);
        Invoke(owner, "BindInteractiveQueueRequest", request, route);
        return request;
    }

    private static object[] WaitingProjects()
    {
        return ((IEnumerable)Invoke(owner, "InteractiveWaitingProjects")).Cast<object>().ToArray();
    }

    private static void CheckQueuePriorityPolicies(Assembly assembly)
    {
        object oldWindow = Field(owner, "interactiveWindowOpen");
        var culture = Thread.CurrentThread.CurrentUICulture;
        try
        {
            Invoke(owner, "ClearInteractiveRuntime", true);
            var route = Route("sequential"); Set(route, "Priority", 72);
            var saved = Save(route);
            Check((int)Get(Load(saved), "Priority") == 72, "Project priority persists and copies through the normal project XML");
            saved.Attribute("priority").Remove(); Check((int)Get(Load(saved), "Priority") == 0, "Existing projects default to priority zero");
            saved.SetAttributeValue("priority", "oops"); Check((int)Get(Load(saved), "Priority") == 0, "Malformed priority uses the safe default");
            var current = GroupBatch(media[0])[0]; var low = GroupBatch(media[1])[0]; var lowTail = GroupBatch(media[2])[0];
            var high = GroupBatch(media[3])[0]; var highTail = GroupBatch(media[0])[0];
            var active = QueueProject("active", 0, current);
            var a = QueueProject("low", 1, low, lowTail); var b = QueueProject("high", 100, high, highTail);
            var equal = QueueProject("equal", 100, GroupBatch(media[1])[0]);
            var triggerQueue = Field(owner, "interactiveTriggerRequests");
            foreach (var request in new[] { a, b, equal }) Invoke(triggerQueue, "Enqueue", request);
            Invoke(owner, "SortInteractiveTriggerQueue");
            Check(((IEnumerable)triggerQueue).Cast<object>().SequenceEqual(new[] { b, equal, a }), "Priority sorts whole trigger invocations and equal priorities remain FIFO");
            Set(a, "ManualQueueOrder", 1L); Invoke(owner, "SortInteractiveTriggerQueue");
            Check(((IEnumerable)triggerQueue).Cast<object>().First() == a, "A manual promotion overrides automatic priority");
            Invoke(triggerQueue, "Clear");
            var barrier = ProtectedRequest(GroupBatch(media[2])[0]); Set(barrier, "IsGroupTransition", true);
            foreach (var request in new[] { a, barrier, b }) Invoke(triggerQueue, "Enqueue", request);
            Invoke(owner, "SortInteractiveTriggerQueue");
            Check(((IEnumerable)triggerQueue).Cast<object>().SequenceEqual(new[] { a, barrier, b }), "Automatic ordering cannot cross a group/default dispatch barrier");
            Invoke(triggerQueue, "Clear"); Set(a, "ManualQueueOrder", 0L);
            Set(current, "BackendFrameId", 100L); Set(low, "BackendFrameId", 200L);
            var activeTail = GroupBatch(media[0])[0]; Set(activeTail, "QueueRequest", active);
            QueueState(current, activeTail, low, lowTail, high, highTail);
            Invoke(owner, "ReorderInteractiveStagedQueue");
            Check(Field(owner, "interactivePending") == activeTail && QueuedEntries().SequenceEqual(new[] { high, highTail, low, lowTail }),
                "Reordering preserves the active invocation and the complete internal media order of both waiting projects");
            QueueState(current, low, lowTail, high, highTail);
            Invoke(owner, "ReorderInteractiveStagedQueue");
            Check(Field(owner, "interactivePending") == null && QueuedEntries().SequenceEqual(new[] { high, highTail, low, lowTail }) &&
                (bool)Get(high, "RequiresOutputConfirmation") && (long)Get(high, "ReplaceAfterFrameId") == 100L && (long)Get(low, "BackendFrameId") == 0,
                "An obsolete prefetched destination is requeued with fresh identity and the replacement anchors to actual output");
            Check(WaitingProjects().SequenceEqual(new[] { b, a }), "Queue editing targets complete waiting invocations and excludes the project already playing");
            Invoke(owner, "ClearInteractiveRuntime", true);
            var standby = GroupBatch(media[2])[0]; Set(standby, "BackendFrameId", 200L);
            QueueState(current, standby); SetField("interactiveActive", true);
            Set(current, "PreventInterrupt", true);
            Invoke(owner, "PrepareInteractiveProtectedHandoff", a);
            Invoke(triggerQueue, "Enqueue", b);
            string sent = null;
            Func<string, Task<string>> accept = command => { sent = command; return Task.FromResult("OK"); };
            ((Task)Invoke(owner, "QueueInteractiveNextCoreAsync", accept)).GetAwaiter().GetResult();
            Check(Field(owner, "interactivePending") == high && sent.StartsWith("PLAY_NEXT " + Get(high, "Path")) && sent.Contains("after_frame_id=100") &&
                (long)Get(high, "MinimumBackendFrameId") >= 200L && ((IEnumerable)triggerQueue).Cast<object>().Single() == a,
                "A higher-priority trigger arriving during STATUS or next-command waits wins before the protected destination is primed");
            Invoke(owner, "ClearInteractiveRuntime", true);
            var phased = PhasedGroup(); Set(phased, "Loop", true);
            var batch = GroupBatch(phased); var phasedRequest = QueueProject("phased", 5, batch);
            var run = Get(batch[0], "PhaseRun");
            Check(Get(run, "QueueRequest") == phasedRequest && Get(Get(run, "Outro"), "QueueRequest") == phasedRequest &&
                Get(Get(batch[0], "GroupLoop"), "QueueRequest") == phasedRequest, "Start, middle, outro and future loop passes share invocation ownership");
            QueueState(current, high, highTail, low, lowTail);
            using (var window = (Form)Activator.CreateInstance(Nested("InteractivePlaybackForm"), new object[] { owner }))
            {
                var handle = window.Handle;
                Invoke(window, "RefreshRuntime");
                var view = (ListView)Field(window, "queueView");
                var viewHandle = view.Handle;
                Check(view.Items.Count == 3 && view.Items[0].Tag == null && view.Items[1].Tag == b && view.Items[2].Tag == a,
                    "The queue UI groups media by invocation and keeps current playback read-only");
                view.Items[1].Selected = true; var originalRow = view.Items[1];
                Invoke(window, "RefreshRuntime");
                Check(view.Items[1] == originalRow && view.SelectedItems.Count == 1,
                    "Unchanged status refreshes preserve native queue rows, selection and scroll state");
                QueueState(current, low, lowTail, high, highTail);
                Invoke(window, "RefreshRuntime");
                Check(view.SelectedItems.Count == 1 && view.SelectedItems[0].Tag == b,
                    "A queue reorder retains selection by invocation rather than row index");
            }
            foreach (string language in new[] { "en-US", "zh-CN", "zh-TW" })
            {
                Thread.CurrentThread.CurrentUICulture = CultureInfo.GetCultureInfo(language);
                using (var dialog = (Form)Activator.CreateInstance(Nested("RouteEditDialog"), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null, new object[] { media, route }, null))
                {
                    var box = (NumericUpDown)Field(dialog, "priorityBox");
                    Check(box.Value == 72 && box.Maximum == 9999, "The localized detached project editor exposes bounded priority");
                    box.Value = 321;
                    Check((int)Get(route, "Priority") == 72, "Cancelling priority editing leaves the project unchanged");
                    var target = New("InteractiveRouteItem"); Invoke(dialog, "Apply", target);
                    Check((int)Get(target, "Priority") == 321, "Applying priority editing updates the project setting");
                }
            }
        }
        finally { Invoke(owner, "ClearInteractiveRuntime", true); SetField("interactiveWindowOpen", oldWindow); Thread.CurrentThread.CurrentUICulture = culture; }
    }

    private static void CheckInteractivePauseControls()
    {
        object oldWindow = Field(owner, "interactiveWindowOpen"), oldProcessing = Field(owner, "processingInteractiveTriggers");
        object oldForm = Field(owner, "interactiveForm");
        using (var window = (Form)Activator.CreateInstance(Nested("InteractivePlaybackForm"), new object[] { owner }))
        try
        {
            Invoke(owner, "ClearInteractiveRuntime", true);
            SetField("interactiveForm", window); SetField("interactiveWindowOpen", true); SetField("processingInteractiveTriggers", true);
            var button = (Button)Field(window, "pauseButton");
            var resume = (Button)Field(window, "resumeButton");
            var seconds = (NumericUpDown)Field(window, "pauseSeconds");
            var timer = (System.Windows.Forms.Timer)Field(window, "pauseTimer");
            var view = (ListView)Field(window, "queueView");
            seconds.Value = 42;
            Invoke(button, "OnClick", EventArgs.Empty);
            Check(timer.Enabled && button.Enabled && resume.Enabled && resume.Text.Contains("42"), "Pause starts a visible countdown on the separate resume button");
            var first = Route("sequential"); Set(first, "IgnoreRetriggerWhilePlaying", true);
            var second = Route("sequential"); Set(second, "Priority", 10); Set(second, "Immediate", false);
            Invoke(owner, "RequestInteractiveRoute", first, "key");
            Invoke(owner, "RequestInteractiveRoute", first, "duplicate");
            Invoke(owner, "RequestInteractiveRoute", second, "button");
            Invoke(timer, "OnTick", EventArgs.Empty);
            var held = WaitingProjects();
            long originalDeadline = (long)Field(owner, "interactivePauseUntil");
            seconds.Value = 60;
            Invoke(button, "OnClick", EventArgs.Empty);
            Check((long)Field(owner, "interactivePauseUntil") > originalDeadline && resume.Text.Contains("60") &&
                WaitingProjects().SequenceEqual(held) && WaitingTriggerCount() == 0, "Repeated pause restarts the chosen duration without releasing or duplicating projects");
            Check(held.Length == 2 && !(bool)Get(held[0], "Immediate") && view.Items.Count == 2 && view.Items[0].Tag == held[0] &&
                WaitingTriggerCount() == 0 && !(bool)Field(owner, "interactiveActive"), "Both trigger modes wait visibly by priority, respecting duplicate suppression without taking over playback");
            Invoke(owner, "ScheduleInteractiveQueueEdit", held[1], false);
            Check(WaitingProjects().First() == held[1] && WaitingTriggerCount() == 0, "Promotion preserves the pause");
            Invoke(owner, "ScheduleInteractiveQueueEdit", held[0], true);
            SetField("interactiveActive", true);
            SetField("interactivePauseUntil", 1L);
            Invoke(timer, "OnTick", EventArgs.Empty);
            Invoke(timer, "OnTick", EventArgs.Empty);
            Check(!timer.Enabled && !resume.Enabled && WaitingTriggerCount() == 1 && WaitingProjects().Single() == held[1],
                "The deadline releases surviving projects once, even after a late timer tick");
            Invoke(button, "OnClick", EventArgs.Empty);
            Invoke(owner, "RequestInteractiveRoute", second, "manual resume");
            Invoke(resume, "OnClick", EventArgs.Empty);
            Check(!timer.Enabled && !resume.Enabled && WaitingTriggerCount() == 2, "Only the resume button releases held projects early");
            Invoke(button, "OnClick", EventArgs.Empty);
            Invoke(owner, "RequestInteractiveRoute", second, "before clear");
            Invoke(owner, "ClearInteractiveRuntime", true);
            Invoke(timer, "OnTick", EventArgs.Empty);
            Check(!timer.Enabled && seconds.Enabled && WaitingProjects().Length == 0, "Clearing cancels the timer and discards held projects");
        }
        finally
        {
            SetField("interactiveForm", oldForm); Invoke(owner, "ClearInteractiveRuntime", true);
            SetField("interactiveWindowOpen", oldWindow); SetField("processingInteractiveTriggers", oldProcessing);
        }
    }

    private static async Task CheckPausedDispatchAsync(StreamReader reader, StreamWriter writer)
    {
        Invoke(owner, "ClearInteractiveRuntime", true);
        SetField("interactiveWindowOpen", true); SetField("processingInteractiveTriggers", false);
        var current = GroupBatch(media[0])[0]; QueueState(current, null); SetField("interactiveActive", true);
        Invoke(owner, "PauseInteractiveTriggers", 60);
        foreach (int index in new[] { 1, 2 })
        {
            var route = ComboRoute(media[index]); Set(route, "Immediate", true);
            Invoke(owner, "RequestInteractiveRoute", route, "pause test");
        }
        var held = WaitingProjects();
        Check(held.Length == 2 && WaitingTriggerCount() == 0 && !(bool)Field(owner, "processingInteractiveTriggers") &&
            Field(owner, "interactiveCurrent") == current && Field(owner, "interactivePending") == null, "Held triggers cannot dispatch or prefetch during playback");
        var first = ((IList)Get(held[0], "Entries"))[0]; var second = ((IList)Get(held[1], "Entries"))[0];
        Invoke(owner, "ResumeInteractiveTriggers");
        Check(await CompleteSoon(reader.ReadLineAsync(), "Resume checks output") == "STATUS", "Manual resume starts verification");
        await writer.WriteLineAsync(BackendStatus(current, "playing", current));
        Check((await CompleteSoon(reader.ReadLineAsync(), "Resume plays first")).StartsWith("PLAY " + Get(first, "Path")), "The first immediate project starts on resume");
        await writer.WriteLineAsync("OK playing");
        Check(await CompleteSoon(reader.ReadLineAsync(), "Second verifies first") == "STATUS", "The second trigger waits for output verification");
        await writer.WriteLineAsync(BackendStatus(first, "playing", first));
        Check((await CompleteSoon(reader.ReadLineAsync(), "Resume queues second")).StartsWith("PLAY_NEXT " + Get(second, "Path")), "Another immediate trigger queues instead of overwriting the first");
        await writer.WriteLineAsync("OK queued");
        for (int attempt = 0; attempt < 200 && (bool)Field(owner, "processingInteractiveTriggers"); attempt++) await Task.Delay(5);
        Check(Field(owner, "interactiveCurrent") == first && Field(owner, "interactivePending") == second, "Manual resume retains both playback snapshots in FIFO order");
    }

    private static async Task CheckPauseWithdrawalAsync(StreamReader reader, StreamWriter writer)
    {
        Invoke(owner, "ClearInteractiveRuntime", true);
        SetField("interactiveActive", true); SetField("processingInteractiveTriggers", true);
        var current = GroupBatch(media[0])[0]; Set(current, "BackendFrameId", 100L);
        var next = GroupBatch(media[1])[0]; var tail = GroupBatch(media[2])[0];
        QueueProject("current", 1, current);
        var project = QueueProject("queued", 2, next, tail);
        QueueState(current, null);
        var handoff = Invoke(owner, "PrepareInteractiveProtectedHandoff", project);
        var sending = (Task)Invoke(owner, "EnsureInteractiveNextQueuedAsync");
        Check((await CompleteSoon(reader.ReadLineAsync(), "Initial prefetch")).StartsWith("PLAY_NEXT " + Get(next, "Path")), "The pending project is sent to the backend");
        Invoke(owner, "PauseInteractiveTriggers", 30);
        var pause = (Task)Field(owner, "interactiveQueueEditTask");
        Check(!pause.IsCompleted, "Pausing waits for an in-flight PLAY_NEXT reply");
        await writer.WriteLineAsync("OK queued"); await CompleteSoon(sending, "The delayed send completes");
        Check(await CompleteSoon(reader.ReadLineAsync(), "Pause verifies output") == "STATUS", "Pause checks the actual output before withdrawing prefetch");
        string status = BackendStatus(current, "playing", next).Replace(" input=", " actual_frame_id=100 input_frame_id=200 input=");
        await writer.WriteLineAsync(status);
        Check(await CompleteSoon(reader.ReadLineAsync(), "Pause clears lookahead") == "PLAY_NEXT_CLEAR 100", "Withdrawal preserves the current output batch");
        Invoke(owner, "PauseInteractiveTriggers", 60);
        var later = QueueProject("later", 1, GroupBatch(media[3])[0]);
        Invoke(owner, "HoldInteractiveProject", later);
        await writer.WriteLineAsync("OK cleared"); await CompleteSoon(pause, "Withdrawal finishes");
        Check(Field(owner, "interactiveCurrent") == current && Field(owner, "interactivePending") == null && QueuedEntries().Length == 0 &&
            WaitingProjects().SequenceEqual(new[] { project, later }) && HandoffTask(handoff).IsCompleted &&
            (long)Get(next, "BackendFrameId") == 0 && (long)Get(next, "MinimumBackendFrameId") >= 200,
            "Withdrawal holds the complete invocation once, releases protected dispatch and retires the discarded frame");
        await CompleteSoon((Task)Invoke(owner, "ResumeInteractiveTriggers"), "Resume releases the held queue");
        SetField("processingInteractiveTriggers", false);
        var dispatch = (Task)Invoke(owner, "ProcessInteractiveTriggerRequestsAsync");
        Check(await CompleteSoon(reader.ReadLineAsync(), "Resume verifies source") == "STATUS", "Resume verifies the preserved source");
        await writer.WriteLineAsync(BackendStatus(current, "playing", current).Replace(" input=", " actual_frame_id=100 input_frame_id=100 input="));
        string replay = await CompleteSoon(reader.ReadLineAsync(), "Withdrawn item is sent again");
        Check(replay.StartsWith("PLAY_NEXT " + Get(next, "Path")) && !replay.Contains("after_frame_id"), "The original next item is sent without its obsolete replacement anchor");
        await writer.WriteLineAsync("OK replay");
        Check(await CompleteSoon(reader.ReadLineAsync(), "Later project verifies output") == "STATUS", "Later projects follow the restored item");
        await writer.WriteLineAsync(BackendStatus(current, "playing", next).Replace(" input=", " actual_frame_id=100 input_frame_id=300 input="));
        await CompleteSoon(dispatch, "Restored dispatch completes");
        Check(Field(owner, "interactivePending") == next && (long)Get(next, "BackendFrameId") == 300 &&
            QueuedEntries().SequenceEqual(new[] { tail, ((IList)Get(later, "Entries"))[0] }), "Resumed projects keep their exact snapshots, tails and order");

        Invoke(owner, "PauseInteractiveTriggers", 30);
        pause = (Task)Field(owner, "interactiveQueueEditTask");
        Check(await CompleteSoon(reader.ReadLineAsync(), "Check output race") == "STATUS", "Pausing a second time verifies again");
        await writer.WriteLineAsync(BackendStatus(next, "playing", next).Replace(" input=", " actual_frame_id=300 input_frame_id=300 input="));
        Check((await CompleteSoon(reader.ReadLineAsync(), "Continue current project")).StartsWith("PLAY_NEXT " + Get(tail, "Path")),
            "A project already on air is not withdrawn and its remaining media still play");
        await writer.WriteLineAsync("OK tail"); await CompleteSoon(pause, "The output race settles");
        Check(Field(owner, "interactiveCurrent") == next && Field(owner, "interactivePending") == tail && WaitingProjects().Single() == later,
            "The newly active project is not held or replayed");

        Invoke(owner, "ClearInteractiveRuntime", true);
        SetField("interactiveActive", true); SetField("processingInteractiveTriggers", true);
        QueueState(next, tail, ((IList)Get(later, "Entries"))[0]);
        var high = QueueProject("priority", 10, GroupBatch(media[0])[0]);
        Invoke(Field(owner, "interactiveTriggerRequests"), "Enqueue", high);
        Invoke(owner, "PauseInteractiveTriggers", 30);
        await CompleteSoon((Task)Field(owner, "interactiveQueueEditTask"), "No withdrawal for internal media");
        Check(Field(owner, "interactivePending") == tail && WaitingTriggerCount() == 0 && QueuedEntries().Length == 0 &&
            WaitingProjects().SequenceEqual(new[] { high, later }), "Pause leaves same-project prefetch alone and merges unsent projects by priority");
    }

    private static async Task CheckPauseWithdrawalRetryAsync(StreamReader reader, StreamWriter writer)
    {
        Invoke(owner, "ClearInteractiveRuntime", true);
        SetField("interactiveActive", true); SetField("processingInteractiveTriggers", true);
        var source = GroupBatch(media[0])[0]; var next = GroupBatch(media[1])[0];
        var project = QueueProject("waiting for normal playback", 0, next);
        QueueState(null, next); SetField("interactivePendingSource", Get(source, "InputSummary"));
        string status = BackendStatus(source, "playing", next).Replace(" input=", " actual_frame_id=400 input_frame_id=500 input=");
        Invoke(owner, "PauseInteractiveTriggers", 60);
        var pause = (Task)Field(owner, "interactiveQueueEditTask");
        Check(await CompleteSoon(reader.ReadLineAsync(), "Check normal playback") == "STATUS", "Normal playback also needs a fresh output anchor");
        await writer.WriteLineAsync(status);
        Check(await CompleteSoon(reader.ReadLineAsync(), "Withdraw from normal playback") == "PLAY_NEXT_CLEAR 400", "Pause anchors to the actual normal input");
        await writer.WriteLineAsync("ERR unavailable"); await CompleteSoon(pause, "The failed withdrawal completes");
        Check(Field(owner, "interactivePending") == next && WaitingProjects().Single() == project && ((IList)Field(owner, "interactivePausedProjects")).Count == 0,
            "A rejected withdrawal keeps the original pending reference without duplicating it");
        var retry = (Task)Invoke(owner, "ReconcileInteractiveBackendStatusAsync", status, Field(owner, "interactiveRuntimeVersion"), Field(owner, "interactiveStatusRevision"), true);
        Check(await CompleteSoon(reader.ReadLineAsync(), "Retry withdrawal") == "PLAY_NEXT_CLEAR 400", "A fresh status retries the failed withdrawal while paused");
        var resume = (Task)Invoke(owner, "ResumeInteractiveTriggers");
        Check(!resume.IsCompleted, "Resume cannot race ahead of a pending withdrawal");
        Invoke(owner, "ClearInteractiveRuntime", true);
        await writer.WriteLineAsync("OK late");
        await CompleteSoon(Task.WhenAll(retry, resume), "Late withdrawal and resume both finish");
        Check(Field(owner, "interactivePending") == null && WaitingProjects().Length == 0 && WaitingTriggerCount() == 0,
            "Clearing during a withdrawal prevents a late acknowledgement or resume from restoring projects");
    }

    private static async Task CheckQueueEditingTcpAsync(TcpListener listener, int port)
    {
        Action<string, int> ignore = (text, generation) => { };
        var client = Activator.CreateInstance(Nested("TcpCommandClient"), new object[] { ignore, ignore, (Action)(() => { }) });
        TcpClient peer = null;
        object oldWindow = Field(owner, "interactiveWindowOpen"), oldProcessing = Field(owner, "processingInteractiveTriggers");
        SetField("commandClient", client); SetField("observedBackendConnectionLoss", 0);
        try
        {
            var accept = listener.AcceptTcpClientAsync(); var connecting = ClientSend(client, port, "STATUS");
            peer = await CompleteSoon(accept, "Queue editing fixture connects");
            var reader = new StreamReader(peer.GetStream()); var writer = new StreamWriter(peer.GetStream()) { AutoFlush = true };
            await CompleteSoon(reader.ReadLineAsync(), "Queue editing initial STATUS"); await writer.WriteLineAsync("OK initial"); await CompleteSoon(connecting, "Queue fixture connected");
            await CheckPausedDispatchAsync(reader, writer);
            await CheckPauseWithdrawalAsync(reader, writer);
            await CheckPauseWithdrawalRetryAsync(reader, writer);
            for (int mode = 0; mode < 11; mode++)
            {
                Invoke(owner, "ClearInteractiveRuntime", true);
                SetField("interactiveWindowOpen", true); SetField("processingInteractiveTriggers", true);
                var current = GroupBatch(media[0])[0]; Set(current, "BackendFrameId", 100L); Set(current, "PreventInterrupt", true);
                QueueProject("current", 0, current);
                var low = GroupBatch(media[1])[0]; Set(low, "BackendFrameId", 200L);
                var lowTail = GroupBatch(media[2])[0]; var target = GroupBatch(mode == 2 ? media[1] : media[3])[0];
                var a = QueueProject("low", 1, low, lowTail); var b = QueueProject("high", 20, target);
                QueueState(current, low, lowTail); SetField("interactiveActive", true);
                if (mode == 0) { /* delete the entire only prefetched project */ }
                else if (mode == 1 || mode == 6) Invoke(Field(owner, "interactiveQueue"), "Enqueue", target);
                else if (mode == 2 || mode == 3 || mode == 8 || mode == 9 || mode == 10)
                {
                    if (mode == 3) { Set(a, "Priority", 100); Set(b, "Priority", 0); }
                    QueueState(current, null);
                    Invoke(owner, "PrepareInteractiveProtectedHandoff", a);
                    Invoke(Field(owner, "interactiveQueue"), "Dequeue"); SetField("interactivePending", low);
                    Invoke(Field(owner, "interactiveTriggerRequests"), "Enqueue", b);
                }
                var selected = mode == 3 ? b : a;
                // mode 2 exercises automatic priority; mode 3 is explicit manual insertion.
                var edit = (Task)Invoke(owner, "ScheduleInteractiveQueueEdit", mode == 2 || mode == 8 ? null : selected, mode != 2 && mode != 3 && mode != 8);
                Check(await CompleteSoon(reader.ReadLineAsync(), "Queue edit verifies actual output") == "STATUS", "Manual and automatic edits verify actual playback before replacing lookahead");
                bool alreadyPlaying = mode == 4;
                if (mode == 7) Invoke(owner, "ClearInteractiveRuntime", true);
                await writer.WriteLineAsync(BackendStatus(alreadyPlaying ? low : current, "playing", low) +
                    " actual_frame_id=" + (alreadyPlaying ? "200" : "100") + " input_frame_id=200");
                bool failed = mode == 5 || mode == 6 || mode == 8 || mode == 10;
                object added = null;
                if (!alreadyPlaying && mode != 7)
                {
                    string command = await CompleteSoon(reader.ReadLineAsync(), "Queue edit reaches backend");
                    if (mode == 0 || mode == 5 || mode == 9 || mode == 10) Check(command == "PLAY_NEXT_CLEAR 100", "Deleting the final prefetched project clears that batch while retaining the visible protected tail");
                    else Check(command.StartsWith("PLAY_NEXT " + Get(target, "Path")) && command.Contains("after_frame_id=100"),
                        "Deleting/promoting a queued project replaces the backend's old prefetch using the current output anchor");
                    if (mode == 6)
                    {
                        added = QueueProject("received during edit", 5, GroupBatch(media[0])[0]);
                        Invoke(Field(owner, "interactiveTriggerRequests"), "Enqueue", added);
                    }
                    await writer.WriteLineAsync(failed ? "ERR unavailable" : "OK edited");
                }
                await CompleteSoon(edit, "Queue edit completes");
                if (failed)
                {
                    Check(Field(owner, "interactivePending") == low && QueuedEntries().Contains(lowTail) && (long)Get(low, "BackendFrameId") == 200L &&
                        (long)Get(low, "MinimumBackendFrameId") < 200L, "Rejected backend edits restore the original project, all its media and its prefetched identity");
                    if (mode == 6) Check(((IEnumerable)Field(owner, "interactiveTriggerRequests")).Cast<object>().Contains(added),
                        "A trigger arriving during a failed edit survives queue rollback");
                    if (mode == 8 || mode == 10) Check(Field(owner, "interactiveProtectedHandoff").GetType().GetField("Request").GetValue(Field(owner, "interactiveProtectedHandoff")) == a &&
                        ((IEnumerable)Field(owner, "interactiveTriggerRequests")).Cast<object>().Single() == b,
                        "A failed automatic replacement restores the protected handoff and the higher-priority waiting request");
                }
                else if (mode == 9) Check(Field(owner, "interactivePending") == null && Field(owner, "interactiveProtectedHandoff") == null &&
                    QueuedEntries().Length == 0 && ((IEnumerable)Field(owner, "interactiveTriggerRequests")).Cast<object>().Single() == b,
                    "Deleting a protected-handoff destination cannot resurrect it while dispatching a different waiting trigger");
                else if (mode == 7) Check(Field(owner, "interactiveCurrent") == null && QueuedEntries().Length == 0, "An explicit stop during verification cancels the old queue edit");
                else if (mode == 0) Check(Field(owner, "interactivePending") == null && QueuedEntries().Length == 0, "Removing a project also removes all its remaining media");
                else if (mode == 4) Check(Field(owner, "interactiveCurrent") == low, "A destination that starts during verification becomes immutable playing media");
                else
                {
                    Check(Field(owner, "interactiveCurrent") == current && Field(owner, "interactivePending") == target,
                        "Queue changes preserve protected current playback and prime the selected next project");
                    if (mode == 2 || mode == 3)
                    {
                        Check(((IEnumerable)Field(owner, "interactiveTriggerRequests")).Cast<object>().Single() == a &&
                            Field(owner, "interactiveProtectedHandoff").GetType().GetField("Request").GetValue(Field(owner, "interactiveProtectedHandoff")) == b,
                            "A displaced protected-handoff project retains its trigger snapshot and waits behind the promoted one");
                        Check((long)Get(low, "BackendFrameId") == 0, "Replaying a displaced prefetch cannot reuse its old batch identity");
                    }
                }
            }
        }
        finally
        {
            Invoke(owner, "ClearInteractiveRuntime", true);
            if (peer != null) peer.Close(); ((IDisposable)client).Dispose(); SetField("commandClient", null);
            SetField("observedBackendConnectionLoss", 0); SetField("interactiveWindowOpen", oldWindow); SetField("processingInteractiveTriggers", oldProcessing);
        }
    }

    private static async Task CheckQueueDispatchAfterEditCancellationAsync()
    {
        object oldWindow = Field(owner, "interactiveWindowOpen"), oldProcessing = Field(owner, "processingInteractiveTriggers");
        object oldCleanup = Field(owner, "interactiveCleanupTask");
        try
        {
            foreach (bool reopen in new[] { false, true })
            {
                Invoke(owner, "ClearInteractiveRuntime", true);
                SetField("interactiveWindowOpen", true); SetField("processingInteractiveTriggers", false);
                SetField("interactiveCleanupTask", null);
                var edit = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var cleanup = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Task dispatch = null;
                Exception failure = null;
                try
                {
                    SetField("interactiveQueueEditTask", edit.Task);
                    var old = QueueProject("old session", 0, GroupBatch(media[0])[0]);
                    Invoke(Field(owner, "interactiveTriggerRequests"), "Enqueue", old);
                    dispatch = (Task)Invoke(owner, "ProcessInteractiveTriggerRequestsAsync");
                    Check(!dispatch.IsCompleted && WaitingTriggerCount() == 1, "Trigger dispatch waits before dequeuing while a queue edit is pending");
                    Invoke(owner, "ClearInteractiveRuntime", true);
                    if (reopen) SetField("interactiveWindowVersion", (int)Field(owner, "interactiveWindowVersion") + 2);
                    // Hold the new dispatcher at cleanup so this test isolates the old dispatcher.
                    SetField("interactiveCleanupTask", cleanup.Task);
                    var fresh = QueueProject("new session", 10, GroupBatch(media[1])[0]);
                    Invoke(Field(owner, "interactiveTriggerRequests"), "Enqueue", fresh);
                    edit.SetResult(true);
                    await CompleteSoon(dispatch, "The cancelled dispatcher releases the old queue-edit wait");
                    Check(WaitingTriggerCount() == 1 && ((IEnumerable)Field(owner, "interactiveTriggerRequests")).Cast<object>().Single() == fresh,
                        "Stop/reopen during an edit cannot let the old dispatcher steal the new session's trigger");
                }
                catch (Exception ex) { failure = ex; }
                finally
                {
                    SetField("interactiveWindowOpen", false); Invoke(owner, "ClearInteractiveRuntime", true);
                    edit.TrySetResult(true); cleanup.TrySetResult(true);
                }
                if (dispatch != null) await CompleteSoon(dispatch, "Cancelled dispatcher finishes cleanup");
                for (int i = 0; i < 200 && (bool)Field(owner, "processingInteractiveTriggers"); i++) await Task.Delay(5);
                Check(!(bool)Field(owner, "processingInteractiveTriggers"), "Reopened dispatcher exits after the test closes its session");
                if (failure != null) throw failure;
            }
        }
        finally
        {
            SetField("interactiveCleanupTask", oldCleanup); SetField("interactiveWindowOpen", oldWindow);
            SetField("processingInteractiveTriggers", oldProcessing);
        }
    }

    private static void CheckInteractiveQueueManagement(Assembly assembly)
    {
        CheckQueuePriorityPolicies(assembly);
        CheckInteractivePauseControls();
        var context = SynchronizationContext.Current;
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using (var host = new TextBox { Text = "127.0.0.1" })
        using (var portBox = new NumericUpDown { Maximum = 65535, Value = port })
        {
            SetField("hostBox", host); SetField("portBox", portBox); SynchronizationContext.SetSynchronizationContext(null);
            try
            {
                CheckQueueEditingTcpAsync(listener, port).GetAwaiter().GetResult();
                CheckQueueDispatchAfterEditCancellationAsync().GetAwaiter().GetResult();
            }
            finally { listener.Stop(); SetField("hostBox", null); SetField("portBox", null); SynchronizationContext.SetSynchronizationContext(context); }
        }
        Console.WriteLine("PASS: timed trigger pause, countdown, priority, removal, repeat suppression, automatic and manual resume, FIFO TCP playback and cancellation.");
        Console.WriteLine("PASS: pause withdraws prefetched projects, preserves current tails, handles output races, retries failed clears and ignores cancelled replies.");
        Console.WriteLine("PASS: persisted project priorities, FIFO ties, manual queue promotion, project-wide deletion/reordering, transition barriers, protected handoff replacement, prefetched batch clearing, actual-start races, fresh replay identities, stopped/reopened-session dispatch isolation and localized detached priority editors.");
    }
}
