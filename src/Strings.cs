using System;
using System.Collections.Generic;
using System.Globalization;

namespace DiskDuplicator
{
    /// <summary>Interface strings. English and Russian; the system language picks the default.</summary>
    internal static class L
    {
        public static bool Ru = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru" ||
                                CultureInfo.CurrentCulture.TwoLetterISOLanguageName == "ru";

        static readonly Dictionary<string, string[]> d = new Dictionary<string, string[]>();

        static void A(string key, string en, string ru) { d[key] = new string[] { en, ru }; }

        static L()
        {
            A("disk", "Disk", "Диск");
            A("badge.system", "SYSTEM", "СИСТЕМНЫЙ");

            A("nav.backup", "Disk → File", "Диск → Файл");
            A("nav.restore", "File → Disk", "Файл → Диск");
            A("nav.clone", "Disk → Disk", "Диск → Диск");
            A("nav.verify", "Verify image", "Проверка образа");
            A("nav.section", "Operations", "Операции");

            A("title.backup", "Back up a disk to a file", "Резервная копия диска в файл");
            A("sub.backup", "Creates a compressed, encrypted .ddup image of the whole disk. The system disk is copied while Windows is running.",
                            "Создаёт сжатый зашифрованный образ .ddup всего диска. Системный диск копируется прямо во время работы Windows.");
            A("title.restore", "Restore a disk from a file", "Восстановление диска из файла");
            A("sub.restore", "Writes a .ddup image back to a disk. Everything on the target disk is replaced.",
                             "Записывает образ .ddup на диск. Всё содержимое целевого диска будет заменено.");
            A("title.clone", "Clone a disk to another disk", "Клонирование диска на диск");
            A("sub.clone", "Copies the disk sector by sector, with all partitions. Everything on the target disk is replaced.",
                           "Копирует диск посекторно со всеми разделами. Всё содержимое целевого диска будет заменено.");
            A("title.verify", "Verify an image", "Проверка образа");
            A("sub.verify", "Reads the whole image and checks the integrity of every block.",
                            "Читает образ целиком и проверяет целостность каждого блока.");

            A("nav.health", "Disk health", "Состояние дисков");
            A("title.health", "Disk health", "Состояние дисков");
            A("sub.health", "Health, temperature, running time and wear, read from the drives themselves (S.M.A.R.T. and the NVMe health log).", "Здоровье, температура, наработка и износ — по данным самих дисков (S.M.A.R.T. и журнал здоровья NVMe).");
            A("health.good", "GOOD", "ХОРОШО");
            A("health.caution", "CAUTION", "ВНИМАНИЕ");
            A("health.bad", "BAD", "ПЛОХО");
            A("health.unknown", "NO DATA", "НЕТ ДАННЫХ");
            A("health.vendor", "Vendor specific", "Атрибут производителя");
            A("health.loading", "Reading the drives…", "Чтение данных с дисков…");
            A("health.nodata", "This drive, or its USB adapter, does not report health data.", "Этот диск или его USB-адаптер не сообщает данные о состоянии.");
            A("health.attrs", "Show all attributes", "Показать все атрибуты");
            A("health.attrs.hide", "Hide attributes", "Скрыть атрибуты");
            A("health.note.threshold", "{0}: the value has reached the failure threshold", "{0}: значение достигло порога отказа");
            A("health.note.realloc", "Reallocated sectors: {0}", "Переназначенные секторы: {0}");
            A("health.note.pending", "Unstable sectors waiting for reallocation: {0}", "Нестабильные секторы, ожидающие переназначения: {0}");
            A("health.note.uncorrectable", "Uncorrectable sectors: {0}", "Неисправимые секторы: {0}");
            A("health.note.life", "SSD life left: {0}%", "Остаток ресурса SSD: {0}%");
            A("health.note.critical", "The drive reports a critical warning (0x{0})", "Диск сообщает о критическом предупреждении (0x{0})");
            A("health.note.hot", "The drive is overheating", "Диск перегревается");
            A("health.note.spare", "Spare space {0}% is below the threshold {1}%", "Резерв {0}% ниже порога {1}%");
            A("health.note.media", "Media and data integrity errors: {0}", "Ошибки носителя и целостности данных: {0}");
            A("health.note.windows", "Windows reports a problem with this drive", "Windows сообщает о проблеме с этим диском");
            A("m.temp", "Temperature", "Температура");
            A("m.hours", "Power-on time", "Наработка");
            A("m.cycles", "Power cycles", "Включений");
            A("m.life", "SSD life left", "Ресурс SSD");
            A("m.written", "Total written", "Всего записано");
            A("m.fw", "Firmware", "Прошивка");
            A("unit.h", "h", "ч");
            A("unit.d", "days", "дн.");
            A("unit.y", "years", "лет");
            A("col.id", "ID", "ID");
            A("col.name", "Attribute", "Атрибут");
            A("col.cur", "Current", "Текущее");
            A("col.worst", "Worst", "Худшее");
            A("col.thr", "Threshold", "Порог");
            A("col.raw", "Raw value", "Значение");
            A("col.value", "Value", "Значение");
            A("nvme.warning", "Critical warning", "Критическое предупреждение");
            A("nvme.temp", "Temperature", "Температура");
            A("nvme.spare", "Available spare", "Доступный резерв");
            A("nvme.sparethr", "Available spare threshold", "Порог резерва");
            A("nvme.used", "Percentage used", "Использовано ресурса");
            A("nvme.read", "Data read", "Прочитано данных");
            A("nvme.written", "Data written", "Записано данных");
            A("nvme.hostreads", "Host read commands", "Команд чтения");
            A("nvme.hostwrites", "Host write commands", "Команд записи");
            A("nvme.cycles", "Power cycles", "Включений");
            A("nvme.hours", "Power-on hours", "Часов работы");
            A("nvme.unsafe", "Unsafe shutdowns", "Небезопасных отключений");
            A("nvme.media", "Media and data integrity errors", "Ошибки носителя и целостности данных");
            A("nvme.errlog", "Error log entries", "Записей в журнале ошибок");

            A("upd.available", "Version {0} is available", "Доступна версия {0}");
            A("upd.button", "Update", "Обновить");
            A("upd.retry", "Try again", "Повторить");
            A("upd.downloading", "Downloading the update… {0}%", "Загрузка обновления… {0}%");
            A("upd.restarting", "Restarting…", "Перезапуск…");
            A("upd.failed", "Update failed: {0}", "Не удалось обновить: {0}");
            A("upd.uptodate", "This is the latest version ({0}).", "Установлена последняя версия ({0}).");
            A("upd.installed", "Updated to version {0}.", "Обновлено до версии {0}.");
            A("upd.err.release", "The release has no verifiable program file.", "В релизе нет файла программы, который можно проверить.");
            A("upd.err.verify", "The downloaded file failed verification and was discarded.", "Скачанный файл не прошёл проверку и был удалён.");

            A("lbl.srcdisk", "Source disk", "Исходный диск");
            A("lbl.dstdisk", "Target disk", "Целевой диск");
            A("lbl.srcfile", "Image file", "Файл образа");
            A("lbl.dstfile", "Save image as", "Сохранить образ как");
            A("lbl.password", "Password", "Пароль");
            A("lbl.password2", "Repeat password", "Повторите пароль");
            A("lbl.options", "Options", "Параметры");
            A("hint.password", "Leave empty to store the image without encryption. A lost password cannot be recovered.",
                               "Оставьте пустым, чтобы сохранить образ без шифрования. Забытый пароль восстановить невозможно.");
            A("hint.password.open", "Needed only when the image is encrypted.", "Нужен, только если образ зашифрован.");
            A("opt.compress", "Compress the image", "Сжимать образ");
            A("opt.vss", "Use a snapshot (VSS) to copy volumes that are in use", "Использовать снимок (VSS) для копирования занятых томов");
            A("opt.sound", "Play a sound when finished", "Воспроизвести звук по завершении");
            A("run.tgl.sound", "Sound when finished", "Звук по завершении");
            A("run.tgl.shutdown", "Shut down when finished", "Выключить по завершении");
            A("opt.shutdown", "Shut down the computer when finished", "Выключить компьютер по завершении");
            A("health.badge.hint", "Estimate from S.M.A.R.T. data. Click for details.", "Оценка по данным S.M.A.R.T. Нажмите, чтобы открыть подробности.");
            A("verify.ok", "The image is intact", "Образ цел");
            A("verify.ok.line", "Disk in the image: {0}  ·  file: {1}  ·  checked in {2}", "Диск в образе: {0}  ·  файл: {1}  ·  проверено за {2}");
            A("verify.bad", "The image is damaged", "Образ повреждён");
            A("verify.cantopen", "The image cannot be checked", "Не удалось проверить образ");
            A("tip.showpwd", "Show the password", "Показать пароль");
            A("tip.hidepwd", "Hide the password", "Скрыть пароль");
            A("hint.compress", "Makes the image file smaller at the cost of a little more processor time. Data that is already compressed, such as video and archives, barely shrinks.",
                               "Файл образа получается меньше ценой небольшой нагрузки на процессор. Уже сжатые данные, например видео и архивы, почти не уменьшаются.");
            A("hint.vss", "Windows takes a snapshot of each volume, so files that are open or changing are copied in a consistent state. Needed for the system disk. When off, volumes are read as they are at the moment of copying.",
                          "Windows делает снимок каждого тома, поэтому открытые и изменяющиеся файлы копируются в согласованном состоянии. Нужно для системного диска. Если отключить, тома читаются как есть на момент копирования.");
            A("hint.smart", "Only the used part of NTFS volumes is copied: the job is faster and the image is smaller. Turn off to copy every sector, for example to keep deleted files recoverable.",
                            "Копируется только занятая часть томов NTFS: быстрее и образ меньше. Отключите, чтобы копировать все секторы, например ради возможности восстановить удалённые файлы.");
            A("run.shutdown", "The computer will shut down in {0} s", "Компьютер выключится через {0} с");
            A("btn.noshutdown", "Cancel shutdown", "Отменить выключение");
            A("log.shutdown", "The computer shuts down in one minute. To cancel: shutdown /a", "Компьютер выключится через минуту. Отмена: shutdown /a");
            A("opt.grow", "Use all the space of the target disk", "Использовать всё пространство целевого диска");
            A("hint.grow", "When the target is larger, the main partition is extended to fill it. Turn off to keep the original partition sizes and leave the rest unallocated.",
                           "Если целевой диск больше, основной раздел расширяется на всё место. Отключите, чтобы сохранить исходные размеры разделов, а остальное оставить нераспределённым.");
            A("opt.verifywrite", "Verify after writing", "Проверять после записи");
            A("hint.verifywrite", "After writing, everything that was written is read back from the target disk and compared with what was written. This confirms that the data really reached the disk. It takes about as long as the copy itself.",
                                  "После записи всё записанное читается обратно с целевого диска и сравнивается с тем, что было записано. Так можно убедиться, что данные действительно попали на диск. Это занимает примерно столько же времени, сколько само копирование.");
            A("run.verifying", "Verifying what was written…", "Проверка записанного…");
            A("run.cancelled.verify", "The target disk has no partition table now and cannot be used. Run the job again.",
                                      "На целевом диске сейчас нет таблицы разделов, использовать его нельзя. Запустите задание заново.");
            A("opt.smart", "Skip free space on NTFS volumes", "Пропускать свободное место на томах NTFS");
            A("btn.browse", "Browse", "Обзор");
            A("btn.refresh", "Refresh", "Обновить");
            A("btn.start.backup", "Create image", "Создать образ");
            A("btn.start.restore", "Restore", "Восстановить");
            A("btn.start.clone", "Clone", "Клонировать");
            A("btn.start.verify", "Verify", "Проверить");
            A("btn.cancel", "Cancel", "Отмена");
            A("btn.stop", "Stop", "Остановить");
            A("btn.details", "Details", "Подробности");
            A("btn.details.hide", "Hide details", "Скрыть подробности");
            A("tile.verify", "Integrity check", "Проверка");
            A("btn.back", "Done", "Готово");
            A("nodisks", "No disks found.", "Диски не найдены.");
            A("filter.image", "Disk Duplicator image (*.ddup)|*.ddup", "Образ Disk Duplicator (*.ddup)|*.ddup");

            A("val.srcdisk", "Choose the source disk.", "Выберите исходный диск.");
            A("val.dstdisk", "Choose the target disk.", "Выберите целевой диск.");
            A("val.srcfile", "Choose the image file.", "Выберите файл образа.");
            A("val.dstfile", "Choose where to save the image.", "Укажите, куда сохранить образ.");
            A("val.pwdmatch", "The passwords do not match.", "Пароли не совпадают.");
            A("val.nofile", "The image file does not exist.", "Файл образа не найден.");

            A("donate.free", "Free software ·", "Программа бесплатная ·");
            A("donate.link", "buy the author a coffee", "на кофе автору");
            A("donate.title", "Coffee for the author", "На кофе автору");
            A("donate.body", "This program is free. If it helped, you can say thanks.", "Программа бесплатная. Если она помогла, можно сказать спасибо.");
            A("donate.hint", "Point your phone camera at the code", "Наведите камеру телефона");
            A("donate.close", "Close", "Закрыть");

            A("confirm.title","Erase disk {0}?", "Стереть диск {0}?");
            A("confirm.body", "{0}\n{1}\n\nEverything on this disk, including all partitions, will be destroyed and replaced. This cannot be undone.",
                              "{0}\n{1}\n\nВсё содержимое этого диска, включая все разделы, будет уничтожено и заменено. Отменить это нельзя.");
            A("confirm.check", "I understand that all data on this disk will be lost", "Я понимаю, что все данные на этом диске будут потеряны");
            A("confirm.ok", "Erase and continue", "Стереть и продолжить");

            A("run.backup", "Creating image", "Создание образа");
            A("run.restore", "Restoring disk", "Восстановление диска");
            A("run.clone", "Cloning disk", "Клонирование диска");
            A("run.verify", "Verifying image", "Проверка образа");
            A("run.preparing", "Preparing…", "Подготовка…");
            A("run.working", "In progress", "Выполняется");
            A("run.stopping", "Stopping…", "Остановка…");
            A("run.done", "Completed", "Завершено");
            A("run.failed", "Failed", "Ошибка");
            A("run.cancelled", "Stopped", "Остановлено");
            A("run.stats", "{0} of {1}  ·  {2}/s  ·  {3} left", "{0} из {1}  ·  {2}/с  ·  осталось {3}");
            A("run.elapsed", "{0} of {1}  ·  {2}", "{0} из {1}  ·  {2}");

            A("log.source", "Source: {0}, {1}", "Источник: {0}, {1}");
            A("log.target", "Target: {0}, {1}", "Цель: {0}, {1}");
            A("log.larger", "The target is larger than the source; the extra space stays unallocated.", "Цель больше источника; лишнее место останется нераспределённым.");
            A("log.grow.ok", "The main partition now takes the whole disk: {0}", "Основной раздел расширен на весь диск: {0}");
            A("log.grow.fsfail", "The partition was enlarged to {0}, but the file system could not be extended automatically. Extend the volume in Disk Management.",
                                 "Раздел увеличен до {0}, но расширить файловую систему автоматически не удалось. Расширьте том в «Управлении дисками».");
            A("log.grow.none", "No partition on this disk can be extended automatically; the extra space stays unallocated.",
                               "На этом диске нет раздела, который можно расширить автоматически; лишнее место останется нераспределённым.");
            A("log.writeverified", "Write verified: {0} read back from the target matches what was written.", "Запись проверена: {0} прочитано с цели и совпадает с записанным.");
            A("err.verifywrite", "Write verification failed: the data read back from the target at byte offset {0} differs from what was written.",
                                 "Проверка записи не пройдена: данные, прочитанные с цели по смещению {0} байт, отличаются от записанных.");
            A("err.verifyread", "Write verification failed: the target could not be read back at byte offset {0}: {1}",
                                "Проверка записи не пройдена: не удалось прочитать цель по смещению {0} байт: {1}");
            A("log.vss", "Creating a snapshot of volume {0}…", "Создаётся снимок тома {0}…");
            A("log.vssfail", "Snapshot of {0} failed ({1}); the volume is copied as is.", "Снимок тома {0} не создан ({1}); том копируется как есть.");
            A("log.used", "Volume {0} — {1} in use of {2}", "Том {0} — занято {1} из {2}");
            A("log.dismount", "Target volumes dismounted: {0}", "Отключено томов на целевом диске: {0}");
            A("log.writing", "Image: {0}", "Образ: {0}");
            A("log.reading", "Image: {0}", "Образ: {0}");
            A("log.enc", "Encryption: AES-256-GCM", "Шифрование: AES-256-GCM");
            A("log.noenc", "Encryption: off", "Шифрование: выключено");
            A("log.summary", "Disk {0} → image {1}; skipped as empty: {2}", "Диск {0} → образ {1}; пропущено как пустое: {2}");
            A("log.clonesummary", "Copied {0}; skipped as free space: {1}", "Скопировано {0}; пропущено как свободное место: {1}");
            A("log.bad", "Unreadable areas replaced with zeros: {0}", "Нечитаемые участки заменены нулями: {0}");
            A("log.restored", "The disk has been written. Image integrity confirmed.", "Диск записан. Целостность образа подтверждена.");
            A("log.verified", "The image is intact.", "Образ цел.");
            A("log.cancelled", "Stopped by the user.", "Остановлено пользователем.");
            A("log.error", "Error: {0}", "Ошибка: {0}");

            A("info.disk", "Disk in image: {0}, {1} {2}", "Диск в образе: {0}, {1} {2}");
            A("info.created", "Created {0} on {1}", "Создан {0} на {1}");
            A("info.enc", "encrypted", "зашифрован");
            A("info.noenc", "not encrypted", "без шифрования");
            A("info.comp", "compressed", "сжат");
            A("info.short", "Disk {0}  ·  file {1}", "Диск {0}  ·  файл {1}");

            A("err.open", "Cannot open {0}: {1}", "Не удалось открыть {0}: {1}");
            A("err.admin", "Disk Duplicator needs administrator rights to read and write disks. Start it again and allow the request.",
                           "Для чтения и записи дисков Disk Duplicator нужны права администратора. Запустите программу снова и разрешите запрос.");
            A("err.denied", "Access to {0} denied. Run the program as administrator.", "Нет доступа к {0}. Запустите программу от имени администратора.");
            A("err.empty", "The source is empty.", "Источник пуст.");
            A("err.notimage", "This is not a Disk Duplicator image.", "Это не образ Disk Duplicator.");
            A("err.version", "The image was made by a newer version of the program.", "Образ создан более новой версией программы.");
            A("err.corrupt", "The image is damaged.", "Образ повреждён.");
            A("err.truncated", "The image is incomplete: the end of the file is missing.", "Образ неполный: отсутствует конец файла.");
            A("err.password", "Wrong password.", "Неверный пароль.");
            A("err.needpassword", "The image is encrypted. Enter the password.", "Образ зашифрован. Введите пароль.");
            A("err.chunk", "The image is damaged (block {0}).", "Образ повреждён (блок {0}).");
            A("err.nodisk", "Disk {0} not found.", "Диск {0} не найден.");
            A("err.systemtarget", "The disk Windows is running from cannot be overwritten. Start the program from a rescue (WinPE) drive or connect the disk to another computer.",
                                  "Нельзя перезаписать диск, с которого запущена Windows. Запустите программу с загрузочного носителя (WinPE) или подключите диск к другому компьютеру.");
            A("err.same", "The source and the target are the same disk.", "Источник и цель — один и тот же диск.");
            A("err.small", "The target disk ({0}) is smaller than required ({1}).", "Целевой диск ({0}) меньше, чем требуется ({1}).");
            A("err.imageontarget", "The image file is stored on the target disk.", "Файл образа находится на целевом диске.");
            A("err.imageonsource", "The image cannot be saved onto the disk being erased.", "Нельзя сохранить образ на стираемый диск.");
            A("err.lost.source", "The source disk stopped responding at {0} (byte offset {1}; Windows error {2}: {3}). The disk dropped out of the system during the job. This is usually the cable, the power, the controller port or the disk itself. Check the connection and the state of the disk, then try again.",
                                 "Исходный диск перестал отвечать на отметке {0} (смещение {1} байт; ошибка Windows {2}: {3}). Диск пропал из системы во время работы — обычно это кабель, питание, порт контроллера или сам диск. Проверьте подключение и состояние диска, затем повторите.");
            A("err.lost.target", "The target disk stopped responding at {0} (byte offset {1}; Windows error {2}: {3}). The disk dropped out of the system during the job. This is usually the cable, the power, the controller port or the disk itself. The target disk has no valid partition table now and cannot be used. Check the connection and the state of the disk, then run the job again.",
                                 "Целевой диск перестал отвечать на отметке {0} (смещение {1} байт; ошибка Windows {2}: {3}). Диск пропал из системы во время работы — обычно это кабель, питание, порт контроллера или сам диск. На целевом диске сейчас нет действительной таблицы разделов, использовать его нельзя. Проверьте подключение и состояние диска, затем запустите задание заново.");
            A("err.readat", "Reading the source failed at byte offset {0} (Windows error {1}: {2}).", "Не удалось прочитать источник по смещению {0} байт (ошибка Windows {1}: {2}).");
            A("err.writeat", "Writing to the target failed at byte offset {0} (Windows error {1}: {2}).", "Не удалось записать на цель по смещению {0} байт (ошибка Windows {1}: {2}).");
            A("log.diagfile", "Diagnostic log: {0}", "Журнал диагностики: {0}");
            A("btn.logfolder", "Open log folder", "Открыть папку журнала");

            // Damaged disks (rescue copy)
            A("run.step.trim", "Returning to skipped areas…", "Возврат к пропущенным участкам…");
            A("run.step.scrape", "Reading damaged areas sector by sector…", "Чтение повреждённых участков по секторам…");
            A("run.step.image", "Writing the rest of the image… {0}%", "Запись оставшейся части образа… {0}%");
            A("run.damage", "Unreadable so far: {0} in {1} areas  ·  skipped for later: {2}", "Не прочитано пока: {0} на {1} участках  ·  отложено на потом: {2}");
            A("run.donedamaged", "Completed with unreadable areas", "Завершено с нечитаемыми участками");
            A("run.donewarn", "Completed with a warning: the copy may be inconsistent", "Завершено с предупреждением: копия может быть несогласованной");
            A("resume.title", "Continue the unfinished copy?", "Продолжить незавершённое копирование?");
            A("resume.body", "An unfinished copy of this disk to this target was found: {0} done, {1} left. Continue it?",
                             "Найдено незавершённое копирование этого диска на этот же целевой диск: готово {0}, осталось {1}. Продолжить его?");
            A("resume.continue", "Continue", "Продолжить");
            A("resume.anyway", "Continue anyway", "Всё равно продолжить");
            A("resume.changed.title", "The source disk was changed", "Исходный диск изменился");
            A("resume.changed.body", "An unfinished copy of this disk to this target was found ({0} done, {1} left), but the source was modified since the copy was interrupted: Windows mounted it or files were changed. Continuing would mix old and new data in the copy. Starting over is recommended; if you continue anyway, the job ends with a warning and the copy must be checked (chkdsk).",
                                     "Найдено незавершённое копирование этого диска на эту цель (готово {0}, осталось {1}), но после прерывания источник изменился: Windows подключала его или файлы менялись. Продолжение смешает в копии старые и новые данные. Рекомендуется начать заново; если всё равно продолжить, задание завершится с предупреждением и копию нужно будет проверить (chkdsk).");
            A("resume.restart", "Start over", "Начать заново");
            A("log.rescue.first", "Read error on the source at {0}. The damaged area is left for later and the copy goes on; it is read again at the end, carefully.",
                                  "Ошибка чтения источника на отметке {0}. Повреждённый участок отложен, копирование продолжается; в конце он будет перечитан бережно.");
            A("log.rescue.first0", "Read error on the source at {0}. The damaged area is left unread and the copy goes on (the time limit for damaged areas is 0: they are not read again).",
                                   "Ошибка чтения источника на отметке {0}. Повреждённый участок пропущен, копирование продолжается (лимит времени на повреждённые участки — 0: повторно они не читаются).");
            A("log.rescue.inuse", "Volumes in use, read without a snapshot: {0}. Files that change during the copy may be inconsistent in the copy. If you can, copy this disk from another computer or from a boot medium.",
                                  "Тома заняты и читаются без снимка: {0}. Файлы, изменяющиеся во время копирования, могут оказаться в копии несогласованными. По возможности копируйте этот диск с другого компьютера или с загрузочного носителя.");
            A("log.rescue.nomapfolder", "Progress cannot be saved anywhere but on the source disk itself, so it is not saved: this copy cannot be continued if it stops.",
                                        "Сохранить ход работы можно только на самом исходном диске, поэтому он не сохраняется: при остановке это копирование нельзя будет продолжить.");
            A("log.rescue.notsaved", "Progress could not be saved: this copy cannot be continued, the next one starts from the beginning.",
                                     "Ход работы сохранить не удалось: это копирование нельзя продолжить, следующее начнётся с начала.");
            A("log.rescue.savedstop", "Progress is saved. To continue later, start the same clone again and choose Continue (command line: --resume).",
                                      "Ход работы сохранён. Чтобы продолжить позже, запустите то же клонирование и выберите «Продолжить» (в командной строке: --resume).");
            A("log.rescue.discarded", "The state of the target is not known after this error, so this copy cannot be continued: the next one starts from the beginning.",
                                      "После этой ошибки состояние целевого диска неизвестно, поэтому это копирование продолжить нельзя: следующее начнётся с начала.");
            A("log.rescue.why.source", "the start of the source disk (its partition table) is different, or it cannot be checked on a disk without a serial number",
                                       "начало исходного диска (таблица разделов) другое, или его нельзя проверить на диске без серийного номера");
            A("log.rescue.snapdrop", "Snapshots are removed: they would keep writing to the failing disk. The disk is read directly from now on.",
                                     "Снимки удалены: они продолжали бы писать на сбоящий диск. Дальше диск читается напрямую.");
            A("log.rescue.nosnap", "The health of this disk is bad: no snapshots are created (they would write to it). The disk is read directly.",
                                   "Состояние этого диска плохое: снимки не создаются (они пишут на диск). Диск читается напрямую.");
            A("log.rescue.notable", "The start of the source (the partition table) could not be read in the first pass: the disk is copied sector for sector, partitions are not enlarged.",
                                    "Начало источника (таблицу разделов) не удалось прочитать в первом проходе: диск копируется посекторно, разделы не расширяются.");
            A("log.rescue.resume", "Continuing an unfinished copy: {0} done, {1} left. What was copied before is not read again.",
                                   "Продолжается незавершённое копирование: готово {0}, осталось {1}. Уже скопированное повторно не читается.");
            A("log.rescue.startover", "An unfinished copy of this disk to this target was found, but this job starts from the beginning (to continue it: Continue in the window, --resume on the command line).",
                                      "Найдено незавершённое копирование этого диска на эту цель, но задание начинается с начала (продолжить: кнопка «Продолжить» в окне или --resume в командной строке).");
            A("log.rescue.noresume", "No unfinished copy of this disk to this target was found; the copy starts from the beginning.",
                                     "Незавершённое копирование этого диска на эту цель не найдено; копирование начинается с начала.");
            A("log.rescue.changed", "An unfinished copy of this disk was found, but it cannot be continued: {0}. The copy starts from the beginning.",
                                    "Найдено незавершённое копирование этого диска, но продолжить его нельзя: {0}. Копирование начинается с начала.");
            A("log.rescue.why.options", "the options that change the layout (enlarging partitions, skipping free space) differ", "отличаются параметры, влияющие на разметку (расширение разделов, пропуск свободного места)");
            A("log.rescue.why.head", "the saved start of the disk is missing or damaged", "сохранённое начало диска отсутствует или повреждено");
            A("log.rescue.why.target", "the target disk was changed since then", "целевой диск с тех пор изменился");
            A("log.rescue.saved", "Progress is saved. Reconnect the source disk and do not open or write to its volumes before continuing; then start the same clone again and choose Continue (command line: --resume). If Windows mounted the volumes in between, the program detects it and asks.",
                                  "Ход работы сохранён. Переподключите исходный диск и до продолжения не открывайте его тома и ничего на них не записывайте; затем запустите то же клонирование и выберите «Продолжить» (в командной строке: --resume). Если Windows за это время подключит тома, программа это обнаружит и спросит.");
            A("log.rescue.saved.target", "Progress is saved. Reconnect the target disk, and do not open or write to the volumes of the source disk before continuing; then start the same clone again and choose Continue (command line: --resume). If the source was written to in between, the program detects it and asks.",
                                         "Ход работы сохранён. Переподключите целевой диск и до продолжения не открывайте тома исходного диска и ничего на них не записывайте; затем запустите то же клонирование и выберите «Продолжить» (в командной строке: --resume). Если на источник за это время что-то записали, программа это обнаружит и спросит.");
            A("log.rescue.noconfirm", "The target does not confirm that written data has reached it (it rejects cache flushes, as some USB adapters and card readers do). The copy goes on, but its progress cannot be saved: if it stops, it cannot be continued.",
                                      "Целевой диск не подтверждает, что записанные данные дошли до него (отклоняет сброс кэша, как некоторые USB-адаптеры и кардридеры). Копирование продолжается, но его ход сохранить нельзя: если оно остановится, продолжить его не получится.");
            A("log.rescue.nofolder", "There is no writable folder for the progress file, so progress is not saved: this copy cannot be continued if it stops.",
                                     "Нет доступной для записи папки для файла хода работы, поэтому он не сохраняется: при остановке это копирование нельзя будет продолжить.");
            A("log.rescue.locked", "Volumes locked for the copy: {0}. They are not accessible to Windows and programs until the job ends.",
                                   "Тома заблокированы на время копирования: {0}. До конца задания они недоступны Windows и программам.");
            A("log.rescue.snapmixed", "{0}: data copied before this point comes from the snapshot, the rest is read from the volume as it is now. Files written in between may be inconsistent in the copy.",
                                      "{0}: данные, скопированные до этого момента, взяты из снимка, остальное читается с тома в текущем состоянии. Файлы, записанные в промежутке, могут оказаться в копии несогласованными.");
            A("log.rescue.note.mixed", "Part of {0} was copied from snapshots and the rest from the live volumes after the snapshots were removed: files written in between may be inconsistent. Check the file system (chkdsk) on the copy.",
                                       "Часть {0} скопирована из снимков, остальное — с работающих томов после удаления снимков: файлы, записанные в промежутке, могут быть несогласованными. Проверьте файловую систему (chkdsk) на копии.");
            A("log.rescue.note.changed", "The source changed between runs of this copy; the copy may be inconsistent. Check the file system (chkdsk) on the copy.",
                                         "Источник изменился между запусками этого копирования; копия может быть несогласованной. Проверьте файловую систему (chkdsk) на копии.");
            A("log.rescue.why.modified", "the source was written to since the copy was interrupted (Windows mounted its volumes, or files were changed), and continuing would mix old and new data. To continue anyway: Continue anyway in the window, --resume-changed on the command line",
                                         "на источник что-то записали после прерывания копирования (Windows подключала его тома или файлы менялись), и продолжение смешало бы старые и новые данные. Продолжить всё равно: «Всё равно продолжить» в окне или --resume-changed в командной строке");
            A("log.rescue.modifiedgo", "The source was written to since the copy was interrupted. Continuing anyway, as asked: the copy may be inconsistent and the job will end with a warning.",
                                       "На источник что-то записали после прерывания копирования. Копирование продолжается, как и запрошено: копия может быть несогласованной, задание завершится с предупреждением.");
            A("log.rescue.lostfinal", "The disk dropped out while the partition table was being written at the end, so this copy cannot be continued: start the copy again from the beginning.",
                                      "Диск отключился во время записи таблицы разделов в самом конце, поэтому это копирование продолжить нельзя: запустите копирование заново с начала.");
            A("log.rescue.verifyresume", "This copy is a continuation: only what this run writes is read back; the part written before is not verified.",
                                         "Это продолжение копирования: перечитывается только записанное в этот раз; записанное ранее не проверяется.");
            A("log.rescue.budgetout", "The time limit for damaged areas ({0} min) is used up: what is still unread stays unread.",
                                      "Лимит времени на повреждённые участки ({0} мин) исчерпан: непрочитанное остаётся непрочитанным.");
            A("log.rescue.summary", "Unreadable: {0} ({1} bytes) in {2} areas, the largest {3}. These areas are zeros in the copy.",
                                    "Не прочитано: {0} ({1} байт) на {2} участках, самый большой — {3}. В копии на их месте нули.");
            A("log.rescue.budget", "Of these, not read because of the time limit: {0} ({1} bytes).", "Из них не прочитано из-за лимита времени: {0} ({1} байт).");
            A("log.rescue.list", "Unreadable areas:", "Нечитаемые участки:");
            A("log.rescue.item", "  offset {0}, {1} ({2} bytes)", "  смещение {0}, {1} ({2} байт)");
            A("log.rescue.itemvol", "  offset {0}, {1} ({2} bytes), volume {3}", "  смещение {0}, {1} ({2} байт), том {3}");
            A("log.rescue.more", "  … and {0} more (all are in the map file)", "  … и ещё {0} (все — в файле карты)");
            A("log.rescue.map", "Map of the damaged areas: {0}", "Карта повреждённых участков: {0}");
            A("log.rescue.side", "Read errors: the rest of the disk is collected in a side file next to the image (up to {0}) and written into the image at the end.",
                                 "Ошибки чтения: остаток диска собирается во временном файле рядом с образом (до {0}) и в конце записывается в образ.");
            A("log.rescue.nospace", "No room for a side file next to the image (needs {0}, free {1}, or the file system has no sparse files): each damaged area is read carefully in place, in order.",
                                    "Нет места для временного файла рядом с образом (нужно {0}, свободно {1}, или файловая система не поддерживает разреженные файлы): каждый повреждённый участок бережно читается на месте, по порядку.");
        }

        public static string T(string key)
        {
            string[] v;
            return d.TryGetValue(key, out v) ? v[Ru ? 1 : 0] : key;
        }

        public static string F(string key, params object[] args)
        {
            return string.Format(T(key), args);
        }
    }
}
