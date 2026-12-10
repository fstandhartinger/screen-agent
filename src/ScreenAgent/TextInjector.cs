using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
namespace ScreenAgent;
internal static class TextInjector
{
    public sealed record Target(IntPtr Window,AutomationElement Element);
    // --selftest-dictation-target on an elevated CI runner (every window there is elevated, like the test itself: no UIPI boundary). Never set by the app.
    internal static volatile bool ElevatedPeersForTests;
    public static Target Bind()=>new(Native.GetForegroundWindow(),AutomationElement.FocusedElement);
    // v0.1.15: one look at the foreground for an ad-hoc dictation (rules in Core DictationTarget). Never throws: a miss is a reason to ask again.
    public static (TargetProbe Probe,Target? Target) Probe(PrivacyPolicy policy,string source)
    {
        IntPtr fg=Native.GetForegroundWindow();
        var kind=Kind(fg,out string process);
        if(kind!=TargetWindow.Real||process.Length==0)return (new(kind,process,null,source),null);
        try
        {
            var t=Bind();
            if(t.Window!=fg)return (new(kind,process,"target-changed",source),null);   // the foreground moved between the two reads
            string? why=SafeWhy(t,policy);
            return (new(kind,process,why,source),why is null?t:null);
        }
        catch(Exception ex){return (new(kind,process,"error:"+ex.GetType().Name,source),null);}   // focus not readable yet (ElementNotAvailable, COM timeout): asked again
    }
    // Key-down resolution (app and --selftest-dictation-target): ask again for ~300 ms; if our own overlay still holds the front, give it back
    // to the window he was in (the hook's window, else the last real foreground) and look once more.
    public static async Task<TargetOutcome<Target>> Resolve(PrivacyPolicy policy,IntPtr hookWindow,IntPtr lastReal)
    {
        int looks=0;
        var outcome=await DictationTarget.Resolve(()=>Probe(policy,++looks==1?"foreground":"settled"),ms=>Task.Delay(ms),()=>Environment.TickCount64);
        if(outcome.Bound||outcome.Last.Window!=TargetWindow.Ours)return outcome;
        IntPtr back=Kind(hookWindow,out _)==TargetWindow.Real?hookWindow:lastReal;
        if(back==IntPtr.Zero||!DesktopNative.IsWindow(back)||!GiveFront(back))return outcome;
        await Task.Delay(60);
        var again=Probe(policy,"restored");
        return DictationTarget.Usable(again.Probe)&&again.Target is {} restored?outcome with{Target=restored,Last=again.Probe,Attempts=outcome.Attempts+1,Refused=null}:outcome;
    }
    static bool GiveFront(IntPtr h)
    {
        uint ft=Native.GetWindowThreadProcessId(Native.GetForegroundWindow(),out _),me=Native.GetCurrentThreadId();bool joined=ft!=0&&ft!=me&&Native.AttachThreadInput(me,ft,true);
        try{return Native.SetForegroundWindow(h);}finally{if(joined)Native.AttachThreadInput(me,ft,false);}
    }
    // Real window, our own overlay, a shell surface or none; process "" when it cannot be read (asked again, never "no field").
    public static TargetWindow Kind(IntPtr window,out string process)
    {
        process="";
        if(window==IntPtr.Zero)return TargetWindow.None;
        Native.GetWindowThreadProcessId(window,out uint pid);
        try{using var p=Process.GetProcessById((int)pid);process=p.ProcessName;}catch(Exception){ /* gone or unreadable: empty name */ }
        var cls=new System.Text.StringBuilder(256);Native.GetClassName(window,cls,cls.Capacity);
        long ex=Native.GetWindowLongPtr(window,-20).ToInt64();
        return DictationTarget.Classify(window,cls.ToString(),process,pid==Environment.ProcessId,(ex&(0x08000000L|0x20L|0x80L))!=0);   // WS_EX_NOACTIVATE|TRANSPARENT|TOOLWINDOW
    }
    // For the log only: what kind of element has the focus (Edit, Document, Pane, ...).
    public static string Control(Target t){try{return t.Element.Current.ControlType.ProgrammaticName.Replace("ControlType.","");}catch(Exception){return "";}   /* element gone */ }
    public static string? Read(AutomationElement root)
    {
        if(root.Current.IsPassword)return null;
        if(root.TryGetCurrentPattern(ValuePattern.Pattern,out var v))return ((ValuePattern)v).Current.Value;
        if(root.TryGetCurrentPattern(TextPattern.Pattern,out var t))return ((TextPattern)t).DocumentRange.GetText(-1).TrimEnd('\r','\n');
        return null;
    }
    // One line, no control characters: what is typed key by key, and what the correction learner compares.
    public static string Sanitize(string text)=>DictationLayout.Flat(text);
    internal static bool Elevated(IntPtr hwnd)=>ElevationRefusal(hwnd) is not null;
    internal static string? ElevationRefusal(IntPtr hwnd)
    {
        Native.GetWindowThreadProcessId(hwnd,out uint pid);
        // An unreadable token fails closed; do not attempt UIPI workarounds.
        try
        {
            using var p=Process.GetProcessById((int)pid);
            if(!OpenProcessToken(p.Handle,8,out var token))return "Notepad process token could not be opened";
            try
            {
                int elevation=0;
                if(!GetTokenInformation(token,20,ref elevation,4,out _))return "Notepad token elevation could not be read";
                return elevation!=0?"Runner launched an elevated Notepad process":null;
            }
            finally{CloseHandle(token);}
        }
        catch(Exception ex){Diag.Fail("elevation-check",ex);return "Notepad elevation check failed: "+ex.GetType().Name;}
    }
    // true = the text went into the target. false = it did not (the reason is in inject.refused); the clipboard is NOT used for a refused text, the caller shows it in a window.
    public static async Task<bool> Inject(Target target,string text,bool clipboard,PrivacyPolicy policy,InputGate? gate=null)
    {
        // v0.1.13: line breaks (light structure from the gateway) stay when the text is pasted; typed key by key an Enter would send or run something, so that is one line.
        string pasted=DictationLayout.ForPaste(text);
        text=Sanitize(text);
        // A Main Agent prompt being typed finishes first (30 s at most); if it does not, the text is refused like any unsafe target.
        using var slot=gate is null?null:await gate.BeginInject(TimeSpan.FromSeconds(30));
        if(gate is not null&&slot is null){Refused("prompt-busy",text);return false;}
        for(int i=0;i<100&&!Native.ModifiersUp;i++)await Task.Delay(10);
        string? why=!Native.ModifiersUp?"modifiers-down":SafeWhy(target,policy);
        if(why is not null){Refused(why,text);return false;}
        if(clipboard&&await Paste(pasted))return true;
        foreach(char c in text)Native.Send(Native.Key(0,false,c,true),Native.Key(0,true,c,true));   // short text, terminals, and a clipboard another program holds
        return true;
    }
    // Ctrl+V with the user's clipboard put back afterwards. false: the clipboard could not be used (another process holds it), nothing was pasted.
    internal static async Task<bool> Paste(string text)
    {
        IDataObject? saved;
        uint? ours;
        try
        {
            uint before=Native.GetClipboardSequenceNumber();
            saved=await WithClipboard(SnapshotClipboard);
            ours=await WithClipboard<uint?>(()=>
            {
                if(Native.GetClipboardSequenceNumber()!=before)return null;
                SetTemporary(text);
                return Native.GetClipboardSequenceNumber();
            });
        }
        catch(System.Runtime.InteropServices.COMException ex){Diag.Fail("inject-clipboard",ex);return false;}   // the caller types the text instead
        if(ours is null)return false;
        try{Native.Send(Native.Key(0x11),Native.Key(0x56),Native.Key(0x56,true),Native.Key(0x11,true));await Task.Delay(400);}
        finally
        {
            try
            {
                if(Native.GetClipboardSequenceNumber()==ours)
                {if(saved is null)Clipboard.Clear();else Clipboard.SetDataObject(saved,true);}
            }
            catch(System.Runtime.InteropServices.COMException ex){Diag.Fail("inject-clipboard-restore",ex);}   // the text is in; his old clipboard could not be put back
        }
        return true;
    }
    // The clipboard's data object is a live view. Materialize its formats before replacing its contents.
    static IDataObject? SnapshotClipboard()
    {
        var current=Clipboard.GetDataObject();
        if(current is null)return null;

        var saved=new DataObject();
        foreach(string format in current.GetFormats(autoConvert:false))
        {
            object value=current.GetData(format,autoConvert:false)
                ?? throw new System.Runtime.InteropServices.COMException("A clipboard format could not be copied.");
            object copy=value switch
            {
                MemoryStream stream=>new MemoryStream(stream.ToArray()),
                System.Windows.Media.Imaging.BitmapSource image=>image.CloneCurrentValue(),
                Array items=>items.Clone(),
                _=>value
            };
            saved.SetData(format,copy,autoConvert:false);
        }
        return saved;
    }
    // CLIPBRD_E_CANT_OPEN while a clipboard manager or an RDP session holds it: a few tries, 50 ms apart.
    static async Task<T> WithClipboard<T>(Func<T> action)
    {
        for(int attempt=1;;attempt++)
        {
            try{return action();}
            catch(System.Runtime.InteropServices.COMException) when(attempt<5){await Task.Delay(50);}   // retried; the last attempt throws to the caller, which logs it
        }
    }
    public static bool Terminal(IntPtr window)
    {
        Native.GetWindowThreadProcessId(window,out uint pid);
        try{using var p=Process.GetProcessById((int)pid);return p.ProcessName is "WindowsTerminal" or "conhost" or "OpenConsole" or "cmd" or "powershell" or "pwsh";}catch(Exception){return true;}   /* unreadable process: treated as a terminal */
    }
    public static string ProcessName(IntPtr window)
    {
        Native.GetWindowThreadProcessId(window,out uint pid);using var p=Process.GetProcessById((int)pid);return p.ProcessName;
    }
    public static bool Safe(Target target,PrivacyPolicy policy)=>SafeWhy(target,policy) is null;
    // Why a target is refused (null = safe): target-changed | elevated | focus-changed | password | blocked-window | locked-host | error:<type>.
    public static string? SafeWhy(Target target,PrivacyPolicy policy)
    {
        try
        {
            if(Native.GetForegroundWindow()!=target.Window)return "target-changed";
            if(!ElevatedPeersForTests&&Elevated(target.Window))return "elevated";
            if(!Automation.Compare(target.Element,AutomationElement.FocusedElement))return "focus-changed";
            if(target.Element.Current.IsPassword)return "password";
            // Password fields and elevated windows above are the real dictation fences; the config lists (empty by default) can add windows.
            var info=PrivacyCapture.Describe(target.Window,policy,policy.ExtraDomains.Length>0);
            if(info.Blocked)return "blocked-window";
            return PrivacyPolicy.LockedHost(info.Process)?"locked-host":null;
        }
        catch(Exception ex){Diag.Fail("inject-safe",ex);return "error:"+ex.GetType().Name;}   // unreadable target fails closed
    }
    // inject.refused {why, chars}: nothing was typed. Never the text itself.
    static void Refused(string why,string text)=>Diag.Event("inject.refused",new(){["why"]=why,["chars"]=text.Length});
    static void SetTemporary(string text)
    {
        var data=new DataObject();data.SetData(DataFormats.UnicodeText,text);
        data.SetData("ExcludeClipboardContentFromMonitorProcessing",new MemoryStream(new byte[]{0,0,0,0}));
        Clipboard.SetDataObject(data,true);
    }
    [System.Runtime.InteropServices.DllImport("advapi32.dll",SetLastError=true)] static extern bool OpenProcessToken(IntPtr p,uint access,out IntPtr token);
    [System.Runtime.InteropServices.DllImport("advapi32.dll",SetLastError=true)] static extern bool GetTokenInformation(IntPtr t,int info,ref int value,int size,out int len);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]static extern bool CloseHandle(IntPtr h);
}
