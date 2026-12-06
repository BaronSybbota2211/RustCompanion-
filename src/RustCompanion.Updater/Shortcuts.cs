namespace RustCompanion.Updater;

/// <summary>
/// После обновления все ярлыки на рабочем столе и в меню «Пуск», которые вели на RustCompanion.exe (в том числе в других папках — например, на старую копию),
/// перенаправляются на установленную новую версию и получают её значок. Работает через стандартный объект Windows WScript.Shell.
/// </summary>
internal static class ShortcutRefresher
{
    public static int Refresh(string installedExe)
    {
        var count = 0;
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type is null) return 0;
            dynamic? shell = Activator.CreateInstance(type);
            if (shell is null) return 0;
            var dir = Path.GetDirectoryName(installedExe) ?? "";
            foreach (var (folder, deep) in Folders())
            {
                if (!Directory.Exists(folder)) continue;
                IEnumerable<string> links;
                try { links = Directory.EnumerateFiles(folder, "*.lnk", deep ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly).ToList(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                foreach (var lnk in links)
                {
                    try
                    {
                        dynamic sc = shell.CreateShortcut(lnk);
                        string target = sc.TargetPath ?? "";
                        if (!string.Equals(Path.GetFileName(target), "RustCompanion.exe", StringComparison.OrdinalIgnoreCase)) continue;
                        sc.TargetPath = installedExe; sc.WorkingDirectory = dir; sc.IconLocation = installedExe + ",0";
                        if (string.Equals(Path.GetFileNameWithoutExtension(lnk), "Rust Companion", StringComparison.OrdinalIgnoreCase)) sc.Description = "Wipe Nexus";   // прежнее описание ярлыка
                        sc.Save();
                        count++;
                        RenameLegacy(lnk);
                    }
                    catch (Exception) { /* нет прав на общий ярлык или повреждённый ярлык — пропускаем */ }
                }
            }
        }
        catch (Exception) { }
        return count;
    }

    /// <summary>Ярлык со старым названием «Rust Companion» получает имя «Wipe Nexus» (если ярлыка с таким именем рядом ещё нет). Цель ярлыка уже перенаправлена выше.</summary>
    private static void RenameLegacy(string lnk)
    {
        try
        {
            if (!string.Equals(Path.GetFileNameWithoutExtension(lnk), "Rust Companion", StringComparison.OrdinalIgnoreCase)) return;
            var target = Path.Combine(Path.GetDirectoryName(lnk) ?? "", "Wipe Nexus.lnk");
            if (!File.Exists(target)) File.Move(lnk, target);
        }
        catch (Exception) { /* нет прав или файл занят — оставляем старое имя, ярлык всё равно работает */ }
    }

    private static IEnumerable<(string Folder, bool Deep)> Folders()
    {
        yield return (Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), false);
        yield return (Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), false);
        yield return (Environment.GetFolderPath(Environment.SpecialFolder.Programs), true);
        yield return (Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), true);
    }
}
