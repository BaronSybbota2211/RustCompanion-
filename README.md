<p align="center">
  <img src="src/RustCompanion.App/Resources/wipe-nexus-logo.png" alt="Wipe Nexus" width="420">
</p>

<h1 align="center">Wipe Nexus</h1>

<p align="center"><b>All-in-One Toolkit for Rust</b><br>Monitor • Control • Survive</p>

<p align="center">
  <a href="https://github.com/BaronSybbota2211/Wipe-Nexus/releases">Релизы</a> ·
  <a href="docs/RELEASES.md">Выпуск обновлений</a> ·
  <a href="docs/BRAND.md">Фирменный стиль</a>
</p>

Wipe Nexus — Windows-приложение (WPF, .NET 10) для игроков Rust: мониторинг серверов и игроков, события и таймеры, Rust+, умные устройства и собственный Rust-сервер в одном окне. **Не читает память игры, не внедряется в процесс Rust, не обходит EAC.**

> Проект ранее назывался **Rust Companion**. Настройки и данные сохраняются: приложение продолжает использовать папку `%LOCALAPPDATA%\RustCompanion`, а файл программы по-прежнему называется `RustCompanion.exe` (так его находят установленные версии и Updater).

## Установка и обновление
**Из релиза.** Скачайте архив `RustCompanion-<версия>-win-x64.zip` со страницы [Releases](https://github.com/BaronSybbota2211/Wipe-Nexus/releases), распакуйте в любую папку и запустите `RustCompanion.exe` (в окне и на ярлыке программа называется Wipe Nexus).

**Из исходников (Windows, .NET 10 SDK).** Запустите `setup.cmd`: restore → сборка → тесты → `publish\RustCompanion.exe` → установка в `%LOCALAPPDATA%\Programs\RustCompanion` → ярлык «Wipe Nexus» на рабочем столе (с иконкой программы; лог — `setup.log`). Старый ярлык «Rust Companion» заменяется. Перед запуском закройте приложение. Вручную:

    dotnet restore
    dotnet test tests/RustCompanion.Tests
    dotnet run --project src/RustCompanion.App

**Обновление.** Раздел «О программе» → «Проверить обновление» → «Установить обновление» (запускает `Updater.exe`: скачивает релиз из GitHub Releases, проверяет SHA-256, закрывает программу, заменяет файлы с откатом при ошибке и запускает новую версию; ярлыки перенаправляются на новую версию). Подробности и порядок публикации релиза — в [docs/RELEASES.md](docs/RELEASES.md).

Данные: `%LOCALAPPDATA%\RustCompanion` (companion.db, logs, secrets) — не затрагиваются обновлением. Версии NuGet-пакетов заданы без проверки — при ошибке restore обновите их.
Проект собирается .NET 10 SDK; на Linux для восстановления/сборки WPF добавьте `-p:EnableWindowsTargeting=true`. Запуск приложения требует Windows.

## Что есть
- **Поиск сервера Rust** (Steam server browser / мастер-сервер Valve) с выпадающим списком, командой `net.connect`, списком игроков по прямым запросам Steam A2S и локальной историей наблюдений (расчётное, не точное время); **горячие клавиши** для отметок событий; **оверлей-HUD** (`docs/SERVER_BROWSER_HOTKEYS_OVERLAY.md`).
- **Справочник РТ и счётчик респавна** — 36 РТ, выбор и отслеживание конкретного РТ на сервере; кнопки «РТ респавн» и «Сброс»; прогноз по интервалу между нажатиями (`docs/MONUMENTS.md`).
- **Ручные таймеры** РТ, Deep Sea, вертолёта, Bradley (история, заметки; интервалы — ваши, помечены как оценка).
- **Чинук / вертолёт / аэрдроп** — кнопки «Чинук замечен», «Вертолёт замечен», «Аэрдроп замечен»; история отдельно по серверам, правка и удаление записей,
  прогноз по медиане интервалов только при достаточных данных (Чинук/вертолёт — от 4 наблюдений; аэрдроп — от 5 и только при регулярных интервалах).
- **Bradley** — кнопка «Bradley уничтожен» запускает отсчёт; интервал/диапазон задаётся для каждого сервера (универсального значения нет).
- **Закрытый контейнер/событие** — 15 минут, предупреждение на 14-й минуте.
- **Гниение** — до 5 уже гниющих строительных объектов, оценка по HP (замена калькулятора Upkeep).
- **Уведомления** — единый раздел: у каждого события свои переключатели «Оверлей» / «Windows» (по умолчанию всё выключено); оверлей поверх игры.
- Серверы (Steam Query), Steam-профили, наблюдение за игроками (Steam Query, без сторонних сервисов), Telegram/Discord, экспорт/импорт, резервная копия БД, диагностика.

Подробности: `docs/NOTIFICATIONS_AND_FORECASTS.md`, `docs/PLAYER_MONITORING.md`, `docs/DATA_SOURCES.md`, `docs/SECURITY.md`.

## О программе
Версия, дата обновления, источники данных, контакты автора (Барон Суббота, Telegram @Gigibon) и ссылка на добровольное пожертвование — в разделе «О программе» (`ViewModels/About.cs`: `AppInfo`; версия задаётся в `RustCompanion.App.csproj`).

## Структура
`RustCompanion.Core` (логика, БД, клиенты — без UI), `RustCompanion.App` (WPF/MVVM, трей, оверлей, DPAPI), `tests` (xUnit для Core).

## Не реализовано
Планировщик стабильности построек, RCON, автозапуск, глобальная горячая клавиша оверлея, установщик. Rust+ и командный чат реализованы; ограничения описаны в `docs/RUSTPLUS.md`.


## Объединённая сборка
A2S-сборка + Rust+ (вкладки «Rust+» и «Rust+ Устройства»), без BattleMetrics. Подробности, ограничения и чек-лист проверки — в [docs/MERGE_NOTES.md](docs/MERGE_NOTES.md) и [docs/RUSTPLUS.md](docs/RUSTPLUS.md).
