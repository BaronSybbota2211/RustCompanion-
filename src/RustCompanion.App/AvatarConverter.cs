using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media.Imaging;

namespace RustCompanion.App;

/// <summary>
/// Строка с https-адресом аватарки Steam → картинка для &lt;Image&gt;. Загруженные картинки кэшируются в памяти по адресу:
/// списки (команда Rust+, наблюдение) пересоздаются часто, и аватарки не должны каждый раз скачиваться и мигать заново.
/// Пустое значение даёт null: за картинкой остаётся рамка-заглушка.
/// </summary>
public sealed class AvatarConverter : IValueConverter
{
    private static readonly Dictionary<string, BitmapImage> Cache = new();   // доступ только из UI-потока (конвертеры вызываются в нём)

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string s || !Uri.TryCreate(s, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return null;
        if (Cache.TryGetValue(s, out var cached)) return cached;
        try
        {
            var b = new BitmapImage();
            b.BeginInit();
            b.UriSource = uri;
            b.DecodePixelWidth = 72;                       // аватарки показываются мелко: не держим в памяти 184×184
            b.CacheOption = BitmapCacheOption.OnLoad;
            b.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            b.EndInit();
            if (b.IsDownloading)
            {
                b.DownloadCompleted += (_, _) => { if (b.CanFreeze) b.Freeze(); };
                b.DownloadFailed += (_, _) => Cache.Remove(s);   // не запоминаем неудачу: следующая попытка загрузит заново
            }
            else if (b.CanFreeze) b.Freeze();
            Cache[s] = b;
            return b;
        }
        catch (Exception) { return null; }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
