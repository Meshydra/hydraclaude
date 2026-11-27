# Regenerates the README screenshots in docs\ from HydraClaude's demo mode: four made-up profiles
# under C:\Users\you, so no real profile name or user folder ever ends up in the repo.
#
#   powershell -ExecutionPolicy Bypass -File tools\screenshots.ps1 [-Exe path\to\HydraClaude.exe]
#
# The demo window runs beside a real manager without touching it, and is closed afterwards.

param([string]$Exe = "$env:LOCALAPPDATA\ClaudeProfiles\HydraClaude.exe")

$ErrorActionPreference = 'Stop'
$docs = Join-Path (Split-Path $PSScriptRoot) 'docs'

Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System;
using System.Drawing;
using System.Runtime.InteropServices;
public static class Snap
{
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT r, int size);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, System.Text.StringBuilder s, int n);
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }

    // A dialog has no taskbar button, so Process.MainWindowHandle never finds it: look by title.
    public static IntPtr Find(int pid, string title)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, l) =>
        {
            uint owner; GetWindowThreadProcessId(h, out owner);
            var text = new System.Text.StringBuilder(256);
            GetWindowText(h, text, text.Capacity);
            if (owner == pid && IsWindowVisible(h) && text.ToString() == title) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    // PrintWindow renders the window itself, so whatever sits on top of it is never captured.
    // The outer rect includes the invisible resize border, which is cropped back off.
    public static void Save(IntPtr h, string path)
    {
        RECT outer, frame;
        GetWindowRect(h, out outer);
        if (DwmGetWindowAttribute(h, 9, out frame, Marshal.SizeOf(typeof(RECT))) != 0) frame = outer;
        using (var full = new Bitmap(outer.R - outer.L, outer.B - outer.T))
        {
            using (var g = Graphics.FromImage(full))
            {
                var dc = g.GetHdc();
                PrintWindow(h, dc, 2);
                g.ReleaseHdc(dc);
            }
            var crop = new Rectangle(frame.L - outer.L, frame.T - outer.T, frame.R - frame.L, frame.B - frame.T);
            using (var shot = full.Clone(crop, full.PixelFormat)) shot.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        }
    }
}
'@

function Get-DemoShot([string]$demo, [string]$theme, [string]$title, [string]$file) {
    $env:HYDRACLAUDE_DEMO = $demo
    $env:HYDRACLAUDE_THEME = $theme
    $p = Start-Process -FilePath $Exe -PassThru
    try {
        $deadline = (Get-Date).AddSeconds(15)
        $h = [IntPtr]::Zero
        while ($h -eq [IntPtr]::Zero -and (Get-Date) -lt $deadline) {
            Start-Sleep -Milliseconds 300
            $h = [Snap]::Find($p.Id, $title)
        }
        if ($h -eq [IntPtr]::Zero) { throw "No '$title' window from $Exe" }
        Start-Sleep -Milliseconds 800      # let the first paint and the running scan land
        [Snap]::Save($h, (Join-Path $docs $file))
        Write-Host "wrote docs\$file"
    }
    finally {
        Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
        Remove-Item Env:HYDRACLAUDE_DEMO, Env:HYDRACLAUDE_THEME -ErrorAction SilentlyContinue
    }
}

Get-DemoShot '1'   'light' 'HydraClaude' 'window.png'
Get-DemoShot '1'   'dark'  'HydraClaude' 'window-dark.png'
Get-DemoShot 'new' 'light' 'New profile' 'dialog-new.png'
