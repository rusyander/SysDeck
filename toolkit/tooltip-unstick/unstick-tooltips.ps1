# Прячет зависшие всплывающие подсказки — например «Окно из значка» у Telegram.
# Подсказка Windows над кнопками заголовка окна остаётся на экране навсегда, если окно
# свернули или спрятали, пока она была видна: убрать её может только программа-владелец,
# а та про неё забыла. Без этого скрипта она живёт до выхода из программы.
# Ничего не закрывает и не перезапускает: окна подсказок только скрываются (SW_HIDE),
# при следующем наведении программа покажет их как обычно.
#
#   .\unstick-tooltips.ps1           # спрятать и показать итог на 3 секунды
#   .\unstick-tooltips.ps1 -NoWait   # без паузы (для проверок)
param([switch]$NoWait)

Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Collections.Generic;
using System.Runtime.InteropServices;
public static class TipFix {
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    // Visible top-level windows whose class is one of the given tooltip classes.
    public static List<IntPtr> Visible(string[] classes) {
        var set = new HashSet<string>(classes, StringComparer.OrdinalIgnoreCase);
        var list = new List<IntPtr>();
        EnumWindows((h, l) => {
            if (!IsWindowVisible(h)) return true;
            var sb = new StringBuilder(256);
            GetClassName(h, sb, sb.Capacity);
            if (set.Contains(sb.ToString())) list.Add(h);
            return true;
        }, IntPtr.Zero);
        return list;
    }
}
'@

# MicrosoftWindowsTooltip — подсказки кнопок заголовка (Telegram), tooltips_class32 — обычные.
$classes = @('MicrosoftWindowsTooltip', 'tooltips_class32')
$owners = @()
foreach ($h in [TipFix]::Visible($classes)) {
    $procId = 0
    [void][TipFix]::GetWindowThreadProcessId($h, [ref]$procId)
    if ($procId -eq $PID) { continue }
    [void][TipFix]::ShowWindow($h, 0)   # SW_HIDE
    if ([TipFix]::IsWindowVisible($h)) { continue }
    $name = (Get-Process -Id $procId -ErrorAction SilentlyContinue).ProcessName
    $owners += $(if ($name) { $name } else { "pid $procId" })
}

if ($owners.Count -gt 0) {
    Write-Host "Спрятано подсказок: $($owners.Count) ($(($owners | Sort-Object -Unique) -join ', '))"
} else {
    Write-Host 'Зависших подсказок не нашлось.'
}
if (-not $NoWait) { Start-Sleep -Seconds 3 }
