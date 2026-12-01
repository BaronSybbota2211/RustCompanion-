namespace RustCompanion.Updates;

/// <summary>
/// Сигнал «закройся для обновления» между Updater.exe и запущенной программой (именованное событие сеанса Windows). Работает и тогда, когда окно свёрнуто в трей:
/// программа выходит штатным способом, как по пункту «Выход», и успевает сохранить данные.
/// </summary>
public static class UpdateSignal
{
    public const string EventName = @"Local\RustCompanion.RequestExit";

    /// <summary>Посылает сигнал всем запущенным копиям, которые его слушают. true — хотя бы одна копия слушает.</summary>
    public static bool Request()
    {
        try { using var e = EventWaitHandle.OpenExisting(EventName); return e.Set(); }
        catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or PlatformNotSupportedException or UnauthorizedAccessException or IOException) { return false; }
    }

    /// <summary>Начинает слушать сигнал; <paramref name="onRequest"/> вызывается в потоке пула. Dispose останавливает прослушивание.</summary>
    public static IDisposable Listen(Action onRequest)
    {
        try
        {
            var ev = new EventWaitHandle(false, EventResetMode.ManualReset, EventName);
            var reg = ThreadPool.RegisterWaitForSingleObject(ev, (_, timedOut) => { if (!timedOut) { try { onRequest(); } catch (Exception) { } } }, null, Timeout.Infinite, true);
            return new Handle(ev, reg);
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or UnauthorizedAccessException or IOException) { return new Handle(null, null); }
    }

    private sealed class Handle : IDisposable
    {
        private readonly EventWaitHandle? _ev; private readonly RegisteredWaitHandle? _reg;
        public Handle(EventWaitHandle? ev, RegisteredWaitHandle? reg) { _ev = ev; _reg = reg; }
        public void Dispose() { try { _reg?.Unregister(null); } catch (Exception) { } try { _ev?.Dispose(); } catch (Exception) { } }
    }
}
