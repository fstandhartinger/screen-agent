using System.Diagnostics;
using System.Drawing;
using System.Windows.Automation;
using ScreenAgent.Core;
namespace ScreenAgent;
internal sealed record ScreenTextResult(string Process,string Title,string Text,string UiaText,string OcrText,long UiaMs,long OcrMs,long Ms,IntPtr Window);
// Capture only on worker threads. UIA providers can hang inside COM: one bounded, disposable background MTA lane,
// with a wall-clock deadline for the caller and no new lane until the old call has returned.
internal sealed class ScreenTextSource
{
    readonly PrivacyPolicy policy;readonly Func<bool> allowed;
    static int uiaBusy, selectionBusy;
    public ScreenTextSource(PrivacyPolicy policy,Func<bool> allowed){this.policy=policy;this.allowed=allowed;}
    public bool Current(ScreenTextResult result)=>new PrivacyCapture(policy,allowed,captureAddress:false).Allowed(result.Window);
    public Task<ScreenTextResult?> Capture(string reason,CancellationToken ct)=>Capture(reason,ct,null,null);
    public Task<ScreenTextResult?> Capture(string reason,CancellationToken ct,string? reusedOcr,Func<ScreenTextResult,Task>? early=null,IntPtr foreground=default)=>Task.Run(async ()=>
    {
        if(!allowed()||ct.IsCancellationRequested)return null;
        var clock=Stopwatch.StartNew();var fg=Native.GetForegroundWindow();
        if(fg==IntPtr.Zero || (foreground!=IntPtr.Zero&&foreground!=fg))return null;
        var monitor=System.Windows.Forms.Screen.FromHandle(fg).Bounds;
        var privacy=new PrivacyCapture(policy,()=>allowed()&&!ct.IsCancellationRequested&&Native.GetForegroundWindow()==fg,captureAddress:false);
        using var image=privacy.Capture(monitor,true,false,out var info);
        if(image is null||info is null)return null;
        var window=info.Foreground;
        bool Valid()=>allowed()&&!ct.IsCancellationRequested&&Native.GetForegroundWindow()==fg;
        ScreenTextResult Result(string uia,string ocr,long um,long om)=>new(window.Process,ScreenTextLogic.Tidy(window.Title) is {} title?title[..Math.Min(200,title.Length)]:"",ScreenTextLogic.Merge(uia,ocr),uia,ocr,um,om,clock.ElapsedMilliseconds,fg);
        var ocrClock=Stopwatch.StartNew();
        var ocrTask=reusedOcr is not null?Task.FromResult((ScreenTextLogic.Tidy(reusedOcr),0L)):ReadOcr(PrivacyCapture.Png(image),ocrClock,ct,reason=="startup-card" ? 650 : 4000);
        var uiaClock=Stopwatch.StartNew();string uia=await ReadUia(fg,info,ct);long uiaMs=uiaClock.ElapsedMilliseconds;
        if(!Valid())return null;
        if(early is not null&&uia.Split('\n',StringSplitOptions.RemoveEmptyEntries).Length>=10&&!ocrTask.IsCompleted)await early(Result(uia,"",uiaMs,0));
        var (ocr,ocrMs)=await ocrTask;
        return Valid()?Result(uia,ocr,uiaMs,ocrMs):null;
    },ct);
    internal async Task<string?> StartupReference(IntPtr foreground, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        string? Done(string? reference, string source, bool ambiguous = false)
        {
            // only the reference itself (a#xxxxxx / card:N) and where it came from are logged, never the text read
            Diag.Event("startup.card", new() { ["found"] = reference is not null, ["ref"] = reference, ["source"] = source, ["ambiguous"] = ambiguous, ["ms"] = clock.ElapsedMilliseconds });
            return reference;
        }
        if (foreground == IntPtr.Zero) return Done(null, "no-window");
        var privacy = new PrivacyCapture(policy, () => allowed() && !ct.IsCancellationRequested);
        if (!privacy.Allowed(foreground)) return Done(null, "privacy");
        var selected = await ReadSelection(foreground, ct);
        if (!privacy.Allowed(foreground)) return Done(null, "privacy");
        var reference = StartupCard.FindSelected(selected, out var ambiguous);
        if (reference is not null || ambiguous) return Done(reference, "selection", ambiguous);
        // 20 Nov 2026 (Florian): an agent id or card number in the clipboard also counts. Read only, never written;
        // only a short text is looked at and only the reference leaves this method.
        var clip = await ReadClipboardText(ct);
        if (!privacy.Allowed(foreground)) return Done(null, "privacy");
        if (clip.Length is > 0 and <= 400)
        {
            reference = StartupCard.FindSelected(clip, out ambiguous);
            if (reference is not null || ambiguous) return Done(reference, "clipboard", ambiguous);
        }
        reference = StartupCard.Find(UiaDriver.TitleOf(foreground), out ambiguous);
        if (reference is not null || ambiguous) return Done(reference, "title", ambiguous);
        try
        {
            var screen = await Capture("startup-card", ct, null, null, foreground);
            if (screen is null || !privacy.Allowed(foreground)) return Done(null, "screen-none");
            reference = StartupCard.Find(screen.UiaText, out ambiguous);
            if (reference is not null || ambiguous) return Done(reference, "window-text", ambiguous);
            reference = StartupCard.Find(screen.OcrText, out ambiguous);
            return Done(reference, "ocr", ambiguous);
        }
        catch (OperationCanceledException) { /* The startup capture deadline expired. */ return Done(null, "deadline"); }
    }

    // Clipboard access needs an STA thread; bounded so a busy clipboard owner cannot stall the hotkey.
    private static Task<string> ReadClipboardText(CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { tcs.TrySetResult(System.Windows.Forms.Clipboard.ContainsText() ? System.Windows.Forms.Clipboard.GetText() ?? "" : ""); }
            catch { /* The clipboard is optional and may be locked by another app. Use the window sources instead. */ tcs.TrySetResult(""); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(250), ct).ContinueWith(t => t.IsCompletedSuccessfully ? t.Result : "", TaskScheduler.Default);
    }

    // UI Automation providers can hang. Deadline and one background lane keep the hotkey responsive.
    private static async Task<string> ReadSelection(IntPtr foreground, CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref selectionBusy, 1, 0) != 0) return "";
        var selected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var element = AutomationElement.FocusedElement;
                var walker = TreeWalker.RawViewWalker;
                for (int i = 0; element is not null && i < 8 && !ct.IsCancellationRequested; i++)
                {
                    var hwnd = new IntPtr(element.Current.NativeWindowHandle);
                    if (element.Current.IsPassword || (hwnd != IntPtr.Zero && UiaDriver.Root(hwnd) != foreground)) break;
                    if (element.TryGetCurrentPattern(TextPattern.Pattern, out var pattern))
                    {
                        var ranges = ((TextPattern)pattern).GetSelection();
                        var text = string.Join("\n", ranges.Take(4).Select(range => range.GetText(256)));
                        if (!string.IsNullOrWhiteSpace(text)) { selected.TrySetResult(text); break; }
                    }
                    element = walker.GetParent(element);
                }
            }
            catch (Exception) { /* UI Automation is optional; try the masked capture next. */ }
            finally
            {
                selected.TrySetResult("");
                Interlocked.Exchange(ref selectionBusy, 0);
            }
        }) { IsBackground = true, Name = "Startup card selection" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        return await Task.WhenAny(selected.Task, Task.Delay(300, ct)) == selected.Task ? await selected.Task : "";
    }

    static async Task<(string,long)> ReadOcr(byte[] png,Stopwatch clock,CancellationToken ct,int timeoutMs)
    {
        try{var result=await Task.Run(()=>Ocr.ReadMemory(png),ct).WaitAsync(TimeSpan.FromMilliseconds(timeoutMs),ct);return(ScreenTextLogic.Tidy(result.Text),clock.ElapsedMilliseconds);}
        catch{ /* OCR is optional; UIA still supplies speech context. */ return("",clock.ElapsedMilliseconds); } // OCR is optional; do not turn a speech hint into a user-visible failure
    }
    // 250 ms was too tight on a slow machine (integration CI: the walk of a small window needed 306 ms and lost a line). What was read until the budget ends is used; OCR adds the rest.
    internal const int UiaBudgetMs=400;
    internal static async Task<string> ReadUia(IntPtr fg,CaptureInfo info,CancellationToken ct)
    {
        if(Interlocked.CompareExchange(ref uiaBusy,1,0)!=0)return "";
        var lines=new List<string>();var sync=new object();var clock=Stopwatch.StartNew();
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(()=>
        {
            try
            {
                var cache=new CacheRequest{TreeScope=TreeScope.Element};
                foreach(var property in new[]{AutomationElement.NameProperty,AutomationElement.ControlTypeProperty,AutomationElement.IsOffscreenProperty,AutomationElement.IsPasswordProperty,AutomationElement.BoundingRectangleProperty})cache.Add(property);
                var queue=new Queue<AutomationElement>();queue.Enqueue(AutomationElement.FromHandle(fg).GetUpdatedCache(cache));int nodes=0;
                bool More()=>nodes<400&&clock.ElapsedMilliseconds<UiaBudgetMs&&!ct.IsCancellationRequested;
                var walker=TreeWalker.ControlViewWalker;
                while(queue.Count>0&&More())
                {
                    var e=queue.Dequeue();nodes++;
                    try
                    {
                        var c=e.Cached;if(c.IsOffscreen||c.IsPassword)continue;
                        var r=c.BoundingRectangle;
                        if(info.Windows.Any(w=>w.Blocked&&w.Rect.IntersectsWith(new Rectangle((int)r.X,(int)r.Y,(int)r.Width,(int)r.Height))))continue;
                        string? value=null;var t=c.ControlType;
                        if(t==ControlType.Edit){if(e.TryGetCurrentPattern(ValuePattern.Pattern,out var p))value=((ValuePattern)p).Current.Value;}
                        else if(t==ControlType.Text||t==ControlType.Hyperlink||t==ControlType.Button||t==ControlType.ListItem||t==ControlType.TabItem||t==ControlType.MenuItem||t==ControlType.Document)value=c.Name;
                        if(!string.IsNullOrWhiteSpace(value))lock(sync)lines.Add(value);
                        var child=walker.GetFirstChild(e,cache);int children=0;
                        while(child is not null&&More()&&children++<400&&queue.Count<400){queue.Enqueue(child);child=walker.GetNextSibling(child,cache);}
                    }
                    catch(ElementNotAvailableException){ /* The element disappeared between enumeration and reading. */ }
                }
            }
            catch{ } // A failed provider contributes no text; the masked image is still available to OCR.
            finally{Interlocked.Exchange(ref uiaBusy,0);done.TrySetResult();}
        }){IsBackground=true,Name="Screen text UIA"};thread.SetApartmentState(ApartmentState.MTA);thread.Start();
        await Task.WhenAny(done.Task,Task.Delay(UiaBudgetMs+20,ct));
        lock(sync)return ScreenTextLogic.Tidy(string.Join("\n",lines));
    }
}
