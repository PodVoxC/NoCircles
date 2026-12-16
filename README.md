# NoCircles

Нативный музыкальный плеер для Windows (WPF + .NET 10), который подхватывает всю музыку напрямую из вашей папки **osu! `Songs`**, `osu!.db` и `collection.db` — никаких кружочков, только музыка.

## Возможности

* **Поддержка форматов:** `.mp3`, `.ogg`, `.wav`, `.flac`, `.m4a`.
* **Автопоиск папки osu!** через реестр Windows и стандартные пути + кнопка ручного выбора папки `osu!` / `Songs`.
* **Импорт всех коллекций osu!** из `collection.db`, плюс **Избранное**, **Недавние** и собственные плейлисты.
* **Режимы скорости / моды (SoundTouch):** ползунок `0.5x–2.0x`, пресеты **HT 0.75x**, **DC 0.85x**, **DT 1.5x**, **NC 1.5x** и переключение сохранения тональности.

## Установка

1. Скачайте **`NoCircles.zip`** (или `NoCircles.exe`) со страницы [Releases](https://github.com/PodVoxC/NoCircles/releases/latest).
2. Распакуйте в любую папку и запустите **`NoCircles.exe`** — `.NET` устанавливать не нужно.
3. Если Windows SmartScreen покажет предупреждение при первом запуске — нажмите **«Подробнее» → «Выполнить в любом случае»**.

## Горячие клавиши

| Клавиша | Действие |
|---|---|
| `Пробел` | Пауза / Воспроизвести |
| `←` / `→` | Перемотка ±5 сек |
| `Ctrl+←` / `Ctrl+→` | Предыдущий / Следующий трек |
| `↑` / `↓` | Громкость ±5% |
| `Ctrl+F` | Поиск по трекам, артистам, источнику, тегам и мапперам |
| `Ctrl+B` | Скрыть / показать левую панель |
| `S` / `R` / `M` | Случайный порядок / Повтор / Без звука |

## Сборка из исходников

Требуется [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (Windows x64):

```powershell
dotnet publish OsuMusicPlayer.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist/NoCircles
```
