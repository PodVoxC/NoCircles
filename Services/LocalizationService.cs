namespace OsuMusicPlayer.Services;

public static class Loc
{
    public static string CurrentLang { get; private set; } = "ru";

    public static void SetLanguage(string? lang)
    {
        CurrentLang = string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "ru";
    }

    public static bool IsEn => CurrentLang == "en";

    private static readonly Dictionary<string, (string Ru, string En)> Strings = new()
    {
        // Sidebar
        ["sec_library"] = ("БИБЛИОТЕКА", "LIBRARY"),
        ["nav_all"] = ("Все треки", "All Tracks"),
        ["nav_favorites"] = ("Избранное", "Favorites"),
        ["nav_recent"] = ("Недавние", "Recent"),
        ["sec_playlists"] = ("МОИ ПЛЕЙЛИСТЫ", "MY PLAYLISTS"),
        ["sec_collections"] = ("КОЛЛЕКЦИИ OSU!", "OSU! COLLECTIONS"),
        ["loading"] = ("Загрузка...", "Loading..."),
        ["scanning_lib"] = ("Сканирую библиотеку...", "Scanning library..."),
        ["loading_tracks"] = ("Загрузка треков...", "Loading tracks..."),
        ["scan_wait"] = ("Сканирую библиотеку osu! — подождите пару секунд...", "Scanning osu! library — please wait..."),
        ["scan_err"] = ("Ошибка сканирования", "Scan error"),
        ["scan_err_msg"] = ("Не удалось просканировать папку — выберите папку osu! вручную", "Failed to scan folder — please select osu! folder manually"),
        ["updating"] = ("Обновляю...", "Refreshing..."),
        ["scanning"] = ("Сканирую...", "Scanning..."),

        // Topbar & Sort
        ["search_hint"] = ("Поиск... (Ctrl+F)", "Search... (Ctrl+F)"),
        ["sort_added"] = ("По дате", "Date Added"),
        ["sort_title"] = ("По названию", "Title"),
        ["sort_artist"] = ("По исполнителю", "Artist"),
        ["sort_duration"] = ("По длительности", "Duration"),
        ["sort_bpm"] = ("По BPM", "BPM"),
        ["sort_random"] = ("Вперемешку", "Random"),
        ["btn_shuffle"] = ("⇄ Случайно", "⇄ Shuffle"),

        // Table columns
        ["col_track"] = ("ТРЕК", "TRACK"),
        ["col_source"] = ("ИСТОЧНИК / МАППЕР", "SOURCE / MAPPER"),
        ["col_time"] = ("ВРЕМЯ", "TIME"),

        // Empty states
        ["empty_not_found"] = ("Ничего не найдено", "Nothing found"),
        ["empty_no_osu"] = ("Папка osu! не найдена автоматически — укажите её вручную", "osu! folder not found — please pick it manually"),
        ["btn_pick_osu"] = ("Выбрать папку osu! / Songs", "Select osu! / Songs folder"),

        // Now playing & Bottom bar
        ["nothing_playing"] = ("Ничего не играет", "Nothing playing"),
        ["dblclick_hint"] = ("Двойной клик по треку для запуска", "Double-click a track to play"),
        ["select_track"] = ("Выберите трек", "Select a track"),
        ["source_lbl"] = ("Источник", "Source"),
        ["mapper_lbl"] = ("Маппер", "Mapper"),
        ["btn_osu_link"] = ("Открыть на osu.ppy.sh ↗", "Open on osu.ppy.sh ↗"),
        ["btn_track_folder"] = ("Папка трека", "Track folder"),

        // Queue
        ["queue_title"] = ("Очередь", "Queue"),
        ["queue_clear"] = ("Очистить", "Clear"),
        ["queue_manual"] = ("ДОБАВЛЕНО ВРУЧНУЮ (+Q)", "ADDED MANUALLY (+Q)"),
        ["queue_next_shuffle"] = ("ДАЛЕЕ (СЛУЧАЙНАЯ ОЧЕРЕДЬ)", "UP NEXT (SHUFFLED)"),
        ["queue_next_list"] = ("ДАЛЕЕ ПО СПИСКУ", "UP NEXT"),

        // Speed popup
        ["speed_title"] = ("Скорость / Моды", "Speed / Mods"),
        ["speed_pitch"] = ("Сохранять тональность (выкл = NC)", "Preserve pitch (off = NC)"),

        // Settings
        ["settings_title"] = ("Настройки", "Settings"),
        ["settings_sub"] = ("Версия {0} · настройки сохраняются автоматически", "Version {0} · settings are saved automatically"),
        ["set_sec_ui"] = ("ИНТЕРФЕЙС", "INTERFACE"),
        ["set_lang"] = ("Язык интерфейса", "Language"),
        ["set_lang_sub"] = ("Переключается мгновенно без перезапуска.", "Switches instantly without restarting."),
        ["set_covers"] = ("Фоны карт (обложки) в общем списке", "Beatmap backgrounds in track list"),
        ["set_covers_sub"] = ("Ленивая подгрузка миниатюр при прокрутке. Отключение бережёт HDD.", "Lazy-loaded while scrolling. Turn off to save HDD reads."),
        ["set_unicode"] = ("Оригинальные (Unicode / JP) названия", "Original (Unicode / JP) titles"),
        ["set_unicode_sub"] = ("Показывать японские и кириллические названия вместо транслита.", "Show native Japanese/Cyrillic titles instead of romanized."),
        ["set_minifade"] = ("Автопрозрачность мини-плеера", "Mini-player auto-transparency"),
        ["set_minifade_sub"] = ("Плавно становится полупрозрачным через 4 сек без наведения курсора.", "Fades to translucent after 4 seconds without hover."),
        ["set_minideact"] = ("Мини-плеер при потере фокуса", "Show mini-player on focus loss"),
        ["set_minideact_sub"] = ("Автоматически показывает мини-плеер, когда вы переключаетесь на другое окно.", "Automatically pops up mini-player when switching to another app."),
        ["set_sec_sys"] = ("СИСТЕМА И БИБЛИОТЕКА", "SYSTEM & LIBRARY"),
        ["set_autostart"] = ("Автозапуск с Windows (в трей)", "Launch with Windows (to tray)"),
        ["set_autostart_sub"] = ("Запускает NoCircles автоматически скрытым в трей при старте ПК.", "Starts NoCircles minimized to system tray on Windows login."),
        ["set_discord"] = ("Статус в Discord (Rich Presence)", "Discord Rich Presence"),
        ["set_discord_sub"] = ("Показывать текущий трек, обложку и прогресс в профиле Discord.", "Show current track, cover art and progress on your Discord profile."),
        ["rpc_open_osu"] = ("Открыть карту на osu!", "Open beatmap on osu!"),
        ["set_folder"] = ("Папка osu! / Songs", "osu! / Songs folder"),
        ["set_change"] = ("Изменить...", "Change..."),
        ["set_sec_about"] = ("О ПРИЛОЖЕНИИ", "ABOUT"),
        ["set_updates"] = ("Обновления", "Updates"),

        // Tray menu
        ["tray_open"] = ("Открыть плеер", "Open Player"),
        ["tray_mini"] = ("Мини-плеер", "Mini-Player"),
        ["tray_playpause"] = ("Пауза / Воспроизвести", "Play / Pause"),
        ["tray_next"] = ("Следующий трек", "Next Track"),
        ["tray_updates"] = ("Проверить обновления", "Check for Updates"),
        ["tray_exit"] = ("Выход", "Exit"),

        // Context menu & Dialogs
        ["ctx_play"] = ("▶  Воспроизвести", "▶  Play"),
        ["ctx_queue"] = ("+Q  Добавить в очередь", "+Q  Add to Queue"),
        ["ctx_like_add"] = ("♡  В избранное", "♡  Add to Favorites"),
        ["ctx_like_rem"] = ("♥  Убрать из избранного", "♥  Remove from Favorites"),
        ["ctx_in_pl"] = ("✓  В плейлисте «{0}» (убрать)", "✓  In «{0}» (remove)"),
        ["ctx_add_pl"] = ("+  В плейлист «{0}»", "+  Add to «{0}»"),
        ["ctx_pl_item_in"] = ("✓  {0} ({1}) — убрать", "✓  {0} ({1}) — remove"),
        ["ctx_new_pl"] = ("+  Создать новый плейлист...", "+  Create new playlist..."),
        ["ctx_artist_tracks"] = ("Все треки «{0}»", "All tracks by «{0}»"),
        ["ctx_open_folder"] = ("Открыть папку трека", "Open track folder"),
        ["dlg_new_pl"] = ("Новый плейлист", "New Playlist"),
        ["dlg_new_pl_prompt"] = ("Введите название плейлиста:", "Enter playlist name:"),
        ["dlg_create_pl_first"] = ("Плейлистов пока нет. Создать новый и добавить «{0}»?", "No playlists yet. Create one and add «{0}»?"),
        ["dlg_del_pl"] = ("Удалить этот плейлист?", "Delete this playlist?"),
        ["dlg_ok"] = ("Готово", "Done"),
        ["dlg_pick_folder"] = ("Выберите папку с установленной osu! (или папку Songs)", "Select your osu! folder (or Songs folder)"),

        // Updates & Toasts
        ["upd_btn"] = ("⬇ Обновить до {0}", "⬇ Update to {0}"),
        ["upd_avail"] = ("Доступно обновление NoCircles {0}", "NoCircles {0} update available"),
        ["upd_latest"] = ("У вас последняя версия NoCircles ({0})", "You're on the latest NoCircles ({0})"),
        ["upd_title"] = ("Обновление NoCircles", "NoCircles Update"),
        ["upd_confirm"] = ("Обновить NoCircles с {0} до {1}{2}?\n\nПриложение автоматически скачает новую версию и перезапустится. Все настройки и плейлисты сохранятся.{3}",
                           "Update NoCircles from {0} to {1}{2}?\n\nThe app will download the new version and restart automatically. All settings and playlists will be preserved.{3}"),
        ["upd_whatsnew"] = ("\n\nЧто нового:\n{0}", "\n\nWhat's new:\n{0}"),
        ["upd_fail"] = ("Не удалось обновить:\n{0}", "Update failed:\n{0}"),
        ["toast_play_err"] = ("Ошибка воспроизведения: {0}", "Playback error: {0}"),
        ["toast_shuffle_on"] = ("Случайная очередь сгенерирована ({0})", "Shuffled queue generated ({0})"),
        ["toast_shuffle_off"] = ("Случайный порядок выключен", "Shuffle disabled"),
        ["toast_reshuffled"] = ("Очередь перемешана заново", "Queue reshuffled"),
        ["toast_fav_add"] = ("Добавлено в избранное", "Added to Favorites"),
        ["toast_fav_rem"] = ("Убрано из избранного", "Removed from Favorites"),
        ["toast_queued"] = ("В очереди: {0}", "Queued: {0}"),
        ["toast_pl_created"] = ("Плейлист «{0}» создан", "Playlist «{0}» created"),
        ["toast_pl_added"] = ("Добавлено в «{0}»", "Added to «{0}»"),
        ["toast_pl_removed"] = ("Убрано из «{0}»", "Removed from «{0}»"),
        ["toast_rescan_done"] = ("Обновлено: {0}", "Refreshed: {0}"),
        ["toast_loaded_from"] = ("Загружено {0} из {1}", "Loaded {0} from {1}"),
        ["toast_autostart_on"] = ("Автозапуск с Windows включён", "Windows autostart enabled"),
        ["toast_autostart_off"] = ("Автозапуск с Windows выключен", "Windows autostart disabled"),
    };

    public static string T(string key)
    {
        if (Strings.TryGetValue(key, out var pair))
            return IsEn ? pair.En : pair.Ru;
        return key;
    }

    public static string F(string key, params object[] args) =>
        string.Format(T(key), args);

    public static string TracksCount(int count)
    {
        if (IsEn) return count == 1 ? "1 track" : $"{count:N0} tracks";
        int mod100 = count % 100;
        int mod10 = count % 10;
        string word = (mod100 >= 11 && mod100 <= 14) ? "треков"
            : mod10 == 1 ? "трек"
            : (mod10 >= 2 && mod10 <= 4) ? "трека"
            : "треков";
        return $"{count:N0} {word}";
    }
}
