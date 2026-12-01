using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RustCompanion.Updates;

namespace RustCompanion.App.ViewModels;

/// <summary>Сведения о программе: версия и дата обновления обновляются при каждом выпуске (версия — в RustCompanion.App.csproj).</summary>
public static class AppInfo
{
    public const string ProductName = "Rust Companion";
    public const string ReleaseDate = "01.12.2026";
    public const string Author = "Барон Суббота";
    public const string TelegramHandle = "@Gigibon";
    public const string TelegramUrl = "https://t.me/Gigibon";
    public const string DonateUrl = "https://messenger.sbrf.ru/sl/78GY7ELnLQKA7T4d1";

    public static string Version
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v is null ? "?" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
        }
    }
}

public sealed record AboutSource(string Name, string Purpose, string? Url);

public sealed partial class AboutViewModel : ObservableObject
{
    public string ProductName => AppInfo.ProductName;
    public string Version => AppInfo.Version;
    public string ReleaseDate => AppInfo.ReleaseDate;
    public string Author => AppInfo.Author;
    public string TelegramHandle => AppInfo.TelegramHandle;
    public string TelegramUrl => AppInfo.TelegramUrl;
    public string DonateUrl => AppInfo.DonateUrl;

    /// <summary>Откуда программа берёт данные (подробнее — docs/DATA_SOURCES.md).</summary>
    public IReadOnlyList<AboutSource> Sources { get; } = new AboutSource[]
    {
        new("Rust+ (Facepunch Companion API)", "карта сервера, команда, метки, умные устройства, события; по подключению к вашему серверу", "https://rust.facepunch.com"),
        new("RustMaps.com", "карты серверов, монументы, 3D-просмотр, слои ресурсов, животных и зон; требуется ваш ключ API", "https://rustmaps.com"),
        new("BattleMetrics", "поиск карты сервера по названию (ссылка на карту RustMaps)", "https://www.battlemetrics.com"),
        new("Steam Web API", "профили Steam, список серверов (нужен ваш ключ)", "https://steamcommunity.com/dev"),
        new("Valve Server Queries (A2S)", "онлайн, карта и игроки серверов по прямым запросам", "https://developer.valvesoftware.com/wiki/Server_queries"),
        new("Ввод пользователя", "таймеры РТ, вертолёта, Bradley, гниение; прогнозы — оценка по вашим отметкам", null),
    };

    [ObservableProperty] private string _updateStatus = "";
    [ObservableProperty] private bool _updateAvailable;
    [ObservableProperty] private bool _updateBusy;

    /// <summary>Проверяет последний релиз в GitHub Releases (тот же источник, что у Updater.exe) и сообщает, есть ли новая версия.</summary>
    [RelayCommand]
    private async Task CheckUpdateAsync()
    {
        if (UpdateBusy) return;
        UpdateBusy = true; UpdateAvailable = false; UpdateStatus = "Проверяю обновления на GitHub…";
        try
        {
            using var client = new UpdateClient();
            var r = await client.GetLatestAsync(CancellationToken.None);
            GitHubReleases.TryParseVersion(AppInfo.Version, out var current);
            switch (r.Kind)
            {
                case LatestKind.Ok when r.Info!.Version > GitHubReleases.Normalize(current):
                    var note = (r.Info.Notes ?? "").Replace("\r", "").Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim();
                    UpdateAvailable = true;
                    UpdateStatus = $"Доступна версия {r.Info.Version.ToString(3)} (у вас {AppInfo.Version})." + (note is null ? "" : " Что нового: " + note) + " Нажмите «Установить обновление».";
                    break;
                case LatestKind.Ok: UpdateStatus = $"У вас последняя версия ({AppInfo.Version})."; break;
                case LatestKind.NoReleases: UpdateStatus = "На GitHub пока нет опубликованных релизов."; break;
                default: UpdateStatus = r.Message; break;
            }
        }
        catch (Exception ex) { UpdateStatus = "Не удалось проверить обновления: " + ex.Message; }
        finally { UpdateBusy = false; }
    }

    /// <summary>Запускает Updater.exe из папки программы: он сам закроет эту копию, обновит файлы и запустит новую версию.</summary>
    [RelayCommand]
    private void InstallUpdate()
    {
        var dir = System.IO.Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        var updater = System.IO.Path.Combine(dir, "Updater.exe");
        if (!System.IO.File.Exists(updater)) { UpdateStatus = "Updater.exe не найден рядом с программой (" + dir + "). Установите программу через setup.cmd или скачайте полный релиз."; return; }
        try
        {
            Process.Start(new ProcessStartInfo(updater) { UseShellExecute = true, WorkingDirectory = dir });
            UpdateStatus = "Запущен Updater: программа закроется, обновится и откроется снова.";
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { UpdateStatus = "Не удалось запустить Updater: " + ex.Message; }
    }

    [RelayCommand]
    private void OpenLogs()
    {
        var dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RustCompanion", "logs");
        try { System.IO.Directory.CreateDirectory(dir); Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true }); } catch (Exception) { }
    }

    [RelayCommand]
    private void OpenUrl(string? url)
    {
        // открываем только https-адреса, заданные в этой модели
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps) return;
        try { Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); } catch (Exception) { }
    }
}
