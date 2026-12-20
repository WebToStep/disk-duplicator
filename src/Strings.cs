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
            A("run.shutdownnow", "Shutting down the computer…", "Выключение компьютера…");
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

            A("rep.ask", "Send an error report to the developers?", "Отправить отчёт об ошибке разработчикам?");
            A("rep.send", "Send", "Отправить");
            A("rep.skip", "Don't send", "Не отправлять");
            A("rep.what", "What will be sent?", "Что отправится?");
            A("rep.always", "Always send, don't ask", "Отправлять всегда, не спрашивать");
            A("rep.sending", "Sending the report…", "Отправка отчёта…");
            A("rep.sent", "Report sent, number {0}", "Отчёт отправлен, номер {0}");
            A("rep.queued", "No connection — the report will be sent at the next start", "Нет связи — отчёт отправится при следующем запуске");
            A("rep.card.title", "What will be sent", "Что отправится");
            A("rep.card.body", "Exactly this text and nothing else. It has no file paths, volume names, disk serial numbers, or user and computer names.",
                               "Именно этот текст и ничего больше. В нём нет путей к файлам, имён томов, серийных номеров дисков, имён пользователя и компьютера.");
            A("rep.install", "(a random number, made when you press Send)", "(случайный номер, появится при нажатии «Отправить»)");
            A("rep.close", "Close", "Закрыть");
            A("rep.dup", "This error has already been reported in this session; the report was only saved on this computer.",
                         "Об этой ошибке уже сообщено в этом сеансе; отчёт только сохранён на компьютере.");
            A("opt.reports", "Error reports:", "Отчёты об ошибках:");
            A("opt.reports.ask", "ask", "спрашивать");
            A("opt.reports.always", "send always", "отправлять всегда");
            A("opt.reports.never", "don't send", "не отправлять");
            A("hint.reports", "What to do when an operation fails or the program crashes. A report has no file paths, volume names, serial numbers, or user and computer names. \"Don't send\" also deletes reports waiting to be sent.",
                              "Что делать, когда операция завершилась ошибкой или программа упала. В отчёте нет путей к файлам, имён томов, серийных номеров, имён пользователя и компьютера. «Не отправлять» также удаляет отчёты, ждущие отправки.");
            A("opt.resetid", "Reset install number", "Сбросить номер установки");
            A("hint.resetid", "Reports carry a random install number, so reports from one computer can be grouped. Resetting it deletes the number; the next report sent gets a new one.",
                              "В отчётах есть случайный номер установки, чтобы отчёты с одного компьютера можно было сгруппировать. Сброс удаляет номер; следующий отправленный отчёт получит новый.");
            A("opt.resetid.done", "Install number reset", "Номер установки сброшен");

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
            A("run.stage1", "Stage 1 of 2: checking the image", "Этап 1 из 2: проверка образа");
            A("run.stage2", "Stage 2 of 2: writing", "Этап 2 из 2: запись");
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
            A("err.verifyread", "Write verification failed: the target ({2}) could not be read back at byte offset {0}: {1}",
                                "Проверка записи не пройдена: не удалось прочитать цель ({2}) по смещению {0} байт: {1}");
            A("err.io.read", "Could not read the source ({0}) at {1}: {2}", "Не удалось прочитать источник ({0}) на позиции {1}: {2}");
            A("err.io.write", "Could not write to the target ({0}) at {1}: {2}", "Не удалось записать на цель ({0}) на позиции {1}: {2}");
            A("err.gone.hint", "The disk seems to have disconnected. Check its cable and power: USB adapters and docks often drop the connection during long copies. Connect the disk directly to SATA or use an adapter with its own power supply, then run the operation again.",
                               "Похоже, диск отключился. Проверьте его кабель и питание: USB-адаптеры и док-станции часто теряют связь при долгом копировании. Подключите диск напрямую к SATA или через адаптер с собственным питанием и запустите операцию заново.");
            A("err.retried", "It still failed after {0} attempts.", "Ошибка не исчезла после {0} попыток.");
            // T21: I/O error layer
            A("err.io.code", "Windows error code {0}, byte offset {1}.", "Код ошибки Windows {0}, смещение {1} байт.");
            A("err.io.noanswer", "After this error the disk no longer answered, so nothing was replaced with zeros.",
                                 "После этой ошибки диск перестал отвечать, поэтому ничего не было заменено нулями.");
            A("err.io.unknown", "The disk still answers, but this error is not a known sign of a damaged sector, so nothing was replaced with zeros and the operation was stopped.",
                                "Диск отвечает, но эта ошибка не является известным признаком повреждённого сектора, поэтому ничего не было заменено нулями и операция остановлена.");
            A("space.line", "Image: up to {0}", "Образ: до {0}");
            A("space.line.free", "Image: up to {0}  ·  free on {1} {2}", "Образ: до {0}  ·  свободно на {1} {2}");
            A("space.line.comp", "Data: {0}  ·  image ≈ {1} (compressed)", "Данные: {0}  ·  образ ≈ {1} (со сжатием)");
            A("space.line.comp.free", "Data: {0}  ·  image ≈ {1} (compressed)  ·  free on {2} {3}", "Данные: {0}  ·  образ ≈ {1} (со сжатием)  ·  свободно на {2} {3}");
            A("space.estimating", "Estimating the image size…", "Оценка размера образа…");
            A("space.warn", " — may not fit", " — может не поместиться");
            A("space.title", "The image may not fit", "Образ может не поместиться");
            A("space.body", "The image is expected to take about {0} (an approximate estimate), but {1} has only {2} free.\n\nCompression may make the image smaller, but a system disk usually compresses much less than documents or text, so the space may run out during the copy. You can still start: if the space runs out, the copy stops and the unfinished image is deleted.",
                            "Образ, по оценке, займёт около {0} (оценка приблизительная), а на {1} свободно только {2}.\n\nСжатие может уменьшить образ, но системный диск обычно сжимается заметно слабее, чем документы или текст, поэтому место может закончиться во время копирования. Можно всё равно начать: если место закончится, копирование остановится, а неполный образ будет удалён.");
            A("space.title.src", "The image is saved onto the disk being copied", "Образ сохраняется на копируемый диск");
            A("space.onsource", "The image file is on {0}, which is a volume of the disk being backed up. The image would grow on the very disk that is being read. Choose a file on another disk.",
                                "Файл образа находится на {0} — это раздел копируемого диска. Образ будет расти на том самом диске, который читается. Выберите файл на другом диске.");
            A("space.ok", "Start anyway", "Всё равно начать");
            A("val.nospace", "The image does not fit: up to {0} is needed, but {1} has only {2} free. Free up space, choose another drive or turn compression on.",
                             "Образ не поместится: нужно до {0}, а на {1} свободно только {2}. Освободите место, выберите другой диск или включите сжатие.");
            A("log.estimate", "Image size estimate: data {0}, image about {1} with compression (approximate, from a sample)",
                              "Оценка размера образа: данных {0}, образ около {1} со сжатием (приблизительно, по выборке)");
            A("log.estimate.raw", "Image size estimate: up to {0} (compression not taken into account)", "Оценка размера образа: до {0} (сжатие не учтено)");
            A("log.free", "Free space on {0} {1}", "Свободно на {0} {1}");
            A("log.freewarn", "Warning: {0} has {1} free, less than the estimated image size ({2}). The copy may run out of space.",
                              "Внимание: на {0} свободно {1}, это меньше оценки размера образа ({2}). Место может закончиться во время копирования.");
            A("log.onsource", "Warning: the image is saved on {0}, a volume of the disk being backed up.", "Внимание: образ сохраняется на {0} — разделе копируемого диска.");
            A("err.nospace.write", "No space left on {0} while writing the image {1}: it had reached {2}. The unfinished image was deleted. Free up space or choose another drive and run the backup again.",
                                   "На {0} закончилось место при записи образа {1}: он дорос до {2}. Неполный образ удалён. Освободите место или выберите другой диск и запустите резервное копирование заново.");
            A("err.image.write", "Could not write the image {0} (image size so far {1}): {2}", "Не удалось записать образ {0} (размер образа {1}): {2}");
            A("err.image.read", "Could not read the image {0} at {1}: {2}", "Не удалось прочитать образ {0} на позиции {1}: {2}");
            A("err.gone.timeout", "The disk did not come back within {0} s.", "Диск не появился снова за {0} с.");
            A("err.gone.other", "A disk came back under the same number, but it is not the same disk (size or serial number differ), so nothing more was written to it.",
                                "Под тем же номером появился диск, но это другой диск (не совпадает размер или серийный номер), поэтому на него больше ничего не записано.");
            A("err.gone.noserial", "The disk reports no serial number, so after reconnecting it could not be confirmed to be the same disk; the copy was not continued.",
                                   "Диск не сообщает серийный номер, поэтому после переподключения нельзя убедиться, что это тот же диск; копирование не продолжено.");
            A("err.gone.limit", "The disk disconnected too often (reconnected {0} times already).", "Диск отключается слишком часто (уже переподключался {0} раза).");
            A("log.gone.wait", "The target disk stopped responding at {0}. Waiting up to {1} s for it to come back (reconnect {2} of {3})…",
                               "Целевой диск перестал отвечать на позиции {0}. Ожидание до {1} с, пока он вернётся (переподключение {2} из {3})…");
            A("log.gone.still", "Still waiting for the target disk: {0} s", "Всё ещё ждём целевой диск: {0} с");
            A("log.gone.back", "The target disk is back and it is the same disk. The last {0} are written again, then the copy continues.",
                               "Целевой диск вернулся, и это тот же диск. Последние {0} записываются заново, затем копирование продолжится.");
            A("log.gone.verified", "The target disk disconnected during the copy and was reconnected (times: {0}); the write verification above covers the whole copy.",
                                   "Во время копирования целевой диск отключался и был переподключён (раз: {0}); проверка записи выше охватывает всю копию.");
            A("log.gone.noverify", "Warning: the target disk disconnected during the copy and was reconnected (times: {0}). The data around the disconnect was written again, but to be sure, run the copy once more with \"Verify after writing\" turned on.",
                                   "Внимание: во время копирования целевой диск отключался и был переподключён (раз: {0}). Данные около места отключения записаны повторно, но для надёжности запустите копирование ещё раз с включённым параметром «Проверять после записи».");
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
            // T12
            A("err.srcend", "The source {0} ended at about {1}, earlier than its reported size {2}. The disk may have been disconnected, or the file became shorter.",
                            "Источник {0} закончился примерно на {1}, раньше заявленного размера {2}. Возможно, диск отключили или файл стал короче.");
            A("log.snapclean", "Deleted {0} leftover VSS snapshot(s) that an earlier run of this program did not remove.",
                               "Удалено снимков VSS, оставшихся от прошлых запусков программы: {0}.");
            A("log.noshutdown.warn", "The computer was not shut down: the job finished with warnings. Check them first.",
                                     "Компьютер не выключен: задание завершилось с предупреждениями. Сначала проверьте их.");
            A("log.restored", "The disk has been written. Image integrity confirmed.", "Диск записан. Целостность образа подтверждена.");
            A("log.verified", "The image is intact.", "Образ цел.");
            A("perf.line", "Time by stage: {0}; total {1} s, {2}/s (the stages run at the same time; each % is the stage's busy share of the total)",
                           "Время по этапам: {0}; всего {1} с, {2}/с (этапы идут одновременно; % — доля общего времени, когда этап был занят)");
            A("perf.read", "reading {0} s ({1} %)", "чтение {0} с ({1} %)");
            A("perf.read.sp", "reading {0} s ({1} %, {2}/s)", "чтение {0} с ({1} %, {2}/с)");
            A("perf.imageread", "reading the image {0} s ({1} %)", "чтение образа {0} с ({1} %)");
            A("perf.imageread.sp", "reading the image {0} s ({1} %, {2}/s)", "чтение образа {0} с ({1} %, {2}/с)");
            A("perf.encode", "encoding (compression, encryption) {0} s ({1} %)", "кодирование (сжатие, шифрование) {0} с ({1} %)");
            A("perf.decode", "decoding {0} s ({1} %)", "декодирование {0} с ({1} %)");
            A("perf.write", "writing {0} s ({1} %)", "запись {0} с ({1} %)");
            A("perf.write.sp", "writing {0} s ({1} %, {2}/s)", "запись {0} с ({1} %, {2}/с)");
            A("log.cancelled", "Stopped by the user.", "Остановлено пользователем.");
            A("log.error", "Error: {0}", "Ошибка: {0}");

            A("info.disk", "Disk in image: {0}, {1} {2}", "Диск в образе: {0}, {1} {2}");
            A("info.created", "Created {0} on {1}", "Создан {0} на {1}");
            A("info.enc", "encrypted", "зашифрован");
            A("info.noenc", "not encrypted", "без шифрования");
            A("info.comp", "compressed", "сжат");
            A("info.short", "Disk {0}  ·  file {1}", "Диск {0}  ·  файл {1}");

            // T10
            A("run.donewarn", "Done with warnings", "Завершено с предупреждениями");
            A("log.warnings", "Warnings ({0}):", "Предупреждения ({0}):");
            A("warn.nonntfs", "Volume {0} ({1}) is copied without a snapshot: snapshots are made only of NTFS volumes. Files that change during the copy may be inconsistent in it.",
                              "Том {0} ({1}) копируется без снимка: снимки делаются только для томов NTFS. Файлы, изменённые во время копирования, могут оказаться в копии несогласованными.");
            A("warn.snaplive", "Volume {0} — {1} could not be read from the snapshot and was read from the disk itself; this part may be newer than the rest of the copy.",
                               "Том {0} — {1} не удалось прочитать из снимка, они прочитаны с самого диска; эта часть может быть новее остальной копии.");
            A("log.snaptail", "Volume {0} — the last {1} were not returned by the snapshot and were read from the disk itself.",
                              "Том {0} — последние {1} снимок не отдал, они прочитаны с самого диска.");
            A("err.snapgone", "Windows deleted the snapshot of volume {0} during the copy, usually because there was not enough room for shadow copies while the disk was busy writing. The copy would be inconsistent, so it was stopped. Run it again when the disk is less busy, or give shadow copies more room (vssadmin resize shadowstorage).",
                              "Windows удалила снимок тома {0} во время копирования — обычно из-за нехватки места для теневых копий, пока на диск активно шла запись. Копия получилась бы несогласованной, поэтому она остановлена. Запустите копирование снова, когда диск будет менее загружен, или увеличьте место для теневых копий (vssadmin resize shadowstorage).");
            A("err.image.replace", "The new image is complete in {0}, but it could not take the place of {1}: {2} The old image was left as it was.",
                                   "Новый образ полностью записан в {0}, но не удалось заменить им {1}: {2} Старый образ оставлен без изменений.");
            A("cli.exitcodes", "Exit code: 0 success (warnings, if any, are listed at the end), 1 error, 2 wrong arguments.",
                               "Код выхода: 0 — успех (предупреждения, если есть, перечислены в конце), 1 — ошибка, 2 — неверные аргументы.");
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
            // T13
            A("err.corruptstart", "The image is damaged at its beginning. The password is correct.",
                                  "Образ повреждён в самом начале. Пароль верный.");
            A("err.kdfiter", "The image header asks for {0} password key rounds, far more than any version of the program writes. The image is damaged or not supported.",
                             "Заголовок образа требует {0} раундов вычисления ключа из пароля — намного больше, чем записывает любая версия программы. Образ повреждён или не поддерживается.");
            A("cli.pwdvisible", "Warning: a password given with --password is visible to other programs and may stay in the shell history. Use --password-env NAME or --password-stdin instead.",
                                "Внимание: пароль, переданный через --password, виден другим программам и может остаться в истории командной строки. Используйте --password-env ИМЯ или --password-stdin.");
            A("cli.pwdenv", "The environment variable {0} is not set or is empty.", "Переменная окружения {0} не задана или пуста.");
            A("cli.pwdstdin", "No password on standard input: pass it through a pipe or a redirected file, one line.",
                              "Пароль не получен со стандартного ввода: передайте его одной строкой через конвейер или перенаправление из файла.");
            A("cli.pwdmany", "Give the password only one way: --password, --password-env or --password-stdin.",
                             "Укажите пароль только одним способом: --password, --password-env или --password-stdin.");
            // T20: diagnostic log
            A("cli.diaglog", "Diagnostic log: {0}", "Журнал диагностики: {0}");
            A("diag.open", "Open log folder", "Открыть папку журнала");
            A("diag.hint", "The log of this run stays on this computer. Nothing is sent from it.", "Журнал этого запуска остаётся на этом компьютере. Из него ничего не отправляется.");
            A("err.needpassword", "The image is encrypted. Enter the password.", "Образ зашифрован. Введите пароль.");
            A("err.chunk", "The image is damaged (block {0}).", "Образ повреждён (блок {0}).");
            A("err.nodisk", "Disk {0} not found.", "Диск {0} не найден.");
            // T9
            A("err.diskchanged", "The disk list has changed since you chose the disk: Disk {0} is now {1}. Nothing was written. Press Refresh and choose again.",
                                 "Список дисков изменился после того, как вы выбрали диск: под номером {0} теперь {1}. Ничего не записано. Нажмите «Обновить» и выберите диск заново.");
            A("err.diskgone", "The disk list has changed since you chose the disk: Disk {0} is no longer connected. Nothing was written. Press Refresh and choose again.",
                              "Список дисков изменился после того, как вы выбрали диск: диска {0} больше нет. Ничего не записано. Нажмите «Обновить» и выберите диск заново.");
            A("err.sector", "The sector size does not match: the source uses {0}-byte sectors, the target disk uses {1}-byte sectors. The partitions would be unreadable on the target, so nothing was written.",
                            "Размер сектора не совпадает: у источника сектор {0} байт, у целевого диска — {1} байт. Разделы на целевом диске были бы нечитаемы, поэтому ничего не записано.");
            A("err.sector.unknown", "Could not compare the sector size of the source and the target disk, so nothing was written.",
                                    "Не удалось сравнить размер сектора источника и целевого диска, поэтому ничего не записано.");
            A("err.image.share", "The image is opened through a network share on this computer ({0}), so the program cannot tell which disk it is stored on. Nothing was written. Open the image by its local path (for example D:\\Backups\\...) and try again.",
                                 "Образ открыт через сетевую папку этого же компьютера ({0}), поэтому программа не может определить, на каком диске он лежит. Ничего не записано. Откройте образ по локальному пути (например, D:\\Backups\\...) и попробуйте снова.");
            A("err.image.where", "Could not determine which disk the image file is stored on ({0}). To be safe, nothing was written. Copy the image to an ordinary local drive or open it by its local path.",
                                 "Не удалось определить, на каком диске лежит файл образа ({0}). Для безопасности ничего не записано. Скопируйте образ на обычный локальный диск или откройте его по локальному пути.");
            A("note.diskschanged", "The disk list has changed (a disk was connected or removed). The operation was not started: check the disks and choose again.",
                                   "Список дисков изменился (диск подключили или отключили). Операция не запущена: проверьте диски и выберите заново.");
            A("err.systemtarget", "The disk Windows is running from cannot be overwritten. Start the program from a rescue (WinPE) drive or connect the disk to another computer.",
                                  "Нельзя перезаписать диск, с которого запущена Windows. Запустите программу с загрузочного носителя (WinPE) или подключите диск к другому компьютеру.");
            // T11
            A("badge.boot", "BOOT", "ЗАГРУЗОЧНЫЙ");
            A("badge.pagefile", "PAGE FILE", "ФАЙЛ ПОДКАЧКИ");
            A("badge.program", "PROGRAM", "ПРОГРАММА");
            A("badge.protunknown", "PROTECTION UNKNOWN", "ЗАЩИТА НЕИЗВЕСТНА");
            A("badge.tip", "The running Windows or this program needs this disk, so it cannot be chosen as the disk to overwrite.",
                           "Этот диск нужен работающей Windows или самой программе, поэтому его нельзя выбрать для перезаписи.");
            A("err.boottarget", "Disk {0} holds the boot partition of the running Windows (the EFI system partition or the active partition with the Windows Boot Manager). Overwriting it would leave this computer unable to start. Nothing was written. To write to this disk, start the program from a rescue (WinPE) drive or connect the disk to another computer.",
                                "На диске {0} находится загрузочный раздел работающей Windows (системный раздел EFI или активный раздел с диспетчером загрузки Windows). После его перезаписи компьютер не сможет загрузиться. Ничего не записано. Чтобы записать этот диск, запустите программу с загрузочного носителя (WinPE) или подключите диск к другому компьютеру.");
            A("err.pagefiletarget", "Disk {0} holds a Windows page file ({1}). Windows keeps parts of the memory of running programs there, so overwriting the disk while Windows runs can crash the computer and corrupt what is being written. Nothing was written. Move the page file to another disk (System Properties → Advanced → Performance → Virtual memory), restart the computer and try again.",
                                    "На диске {0} находится файл подкачки Windows ({1}). Windows хранит в нём часть памяти работающих программ, поэтому перезапись диска во время работы Windows может привести к сбою компьютера и порче записываемых данных. Ничего не записано. Перенесите файл подкачки на другой диск (Свойства системы → Дополнительно → Быстродействие → Виртуальная память), перезагрузите компьютер и попробуйте снова.");
            A("err.programtarget", "This program is running from Disk {0} ({1}). Overwriting that disk would destroy the program while it works and leave the disk half written. Nothing was written. Copy DiskDuplicator.exe to another disk and start it from there.",
                                   "Программа запущена с диска {0} ({1}). Перезапись этого диска уничтожила бы программу во время работы, и диск остался бы записанным наполовину. Ничего не записано. Скопируйте DiskDuplicator.exe на другой диск и запустите оттуда.");
            A("opt.checkfirst", "Check the image before writing", "Проверить образ перед записью");
            A("hint.checkfirst", "The target disk is erased as soon as writing starts. With this option the whole image is read and checked first, and the disk is touched only if the image is complete and undamaged. It takes about as long as the check of an image.",
                                 "Целевой диск стирается сразу, как только начинается запись. С этим параметром весь образ сначала читается и проверяется, и диск затрагивается только если образ полный и не повреждён. Это занимает примерно столько же, сколько проверка образа.");
            A("log.stage1", "Stage 1 of 2: checking the image. The target disk is not touched yet.", "Этап 1 из 2: проверка образа. Целевой диск пока не затрагивается.");
            A("log.stage2", "Stage 2 of 2: writing.", "Этап 2 из 2: запись.");
            A("log.lockfailed", "Volume {0} on Disk {1} could not be locked: some program still has files open on it. It is dismounted anyway, as the disk is being overwritten; those programs lose their open files and any unsaved changes in them.",
                                "Не удалось заблокировать том {0} на диске {1}: какая-то программа держит на нём открытые файлы. Том всё равно отключается, так как диск перезаписывается; эти программы теряют открытые файлы и несохранённые изменения в них.");
            A("err.same", "The source and the target are the same disk.", "Источник и цель — один и тот же диск.");
            A("err.small", "The target disk ({0}) is smaller than required ({1}).", "Целевой диск ({0}) меньше, чем требуется ({1}).");
            // T-S01: a target smaller than the source.
            A("fit.line", "Data {0} · at least {1} needed on the target disk", "Данных {0} · нужно не меньше {1} на целевом диске");
            A("fit.estimating", "Calculating the used space…", "Подсчёт занятого места…");
            A("fit.shrink", " · volume {0} becomes {1}", " · том {0} станет {1}");
            A("err.shrink.data", "The data does not fit: the source disk holds {0} of data, the target disk is {1}.",
                                 "Данные не поместятся: на исходном диске {0} данных, а целевой диск — {1}.");
            A("err.shrink.move", "The target disk ({0}) is smaller than a copy without moving data needs ({1}): the data of volume {2} lies close to its end. Shrink volume {2} in Windows (Disk Management → Shrink Volume) by at least {3} MB (≈ {4}), then start again.",
                                 "Целевой диск ({0}) меньше, чем нужно для копии без перемещения данных ({1}): данные тома {2} лежат близко к его концу. Сожмите том {2} средствами Windows («Управление дисками» → «Сжать том») не меньше чем на {3} МБ (≈ {4}) и запустите снова.");
            A("err.shrink.block", "The target disk ({0}) is smaller than required ({1}). Partition {2} cannot be made smaller: {3}.",
                                  "Целевой диск ({0}) меньше, чем требуется ({1}). Раздел {2} нельзя уменьшить: {3}.");
            A("err.shrink.small", "The target disk ({0}) is too small: the copy needs at least {1} (the data is {2}; every volume also keeps free room after its last used cluster). Use a target disk of at least {1}.",
                                  "Целевой диск ({0}) слишком мал: для копии нужно не меньше {1} (данных {2}; кроме них в каждом томе остаётся свободное место после последнего занятого кластера). Возьмите целевой диск не меньше {1}.");
            A("err.shrink.table", "The target disk ({0}) is smaller than the source disk ({1}), and the partition table of the source cannot be rebuilt for it: {2}.",
                                  "Целевой диск ({0}) меньше исходного ({1}), а таблицу разделов исходного диска нельзя перестроить под него: {2}.");
            A("err.shrink.oldimage", "The target disk ({0}) is smaller than the disk in the image ({1}). The image has no record of the free space (it was made by an older version), so it can only be restored to a disk of at least {1}.",
                                     "Целевой диск ({0}) меньше диска в образе ({1}). В образе нет данных о свободном месте (он создан старой версией программы), поэтому его можно восстановить только на диск не меньше {1}.");
            A("err.shrink.mismatch", "The partition table does not match the plan for the smaller disk ({0}). The copy was stopped; the target disk is not usable.",
                                     "Таблица разделов не совпадает с планом для меньшего диска ({0}). Копирование остановлено, целевой диск не готов к работе.");
            A("err.shrink.fix", "Volume {0} could not be made smaller on the target disk: {1}. The target disk is not usable.",
                                "Не удалось уменьшить том {0} на целевом диске: {1}. Целевой диск не готов к работе.");
            // T-S02: Windows shrinks the source volume (the "Shrink C: by N" button).
            A("shrinkbtn.button", "Shrink {0} by {1}", "Сжать {0} на {1}");
            A("shrinkbtn.asking", "Asking Windows how far {0} can be shrunk…", "Спрашиваем у Windows, насколько можно сжать {0}…");
            A("shrinkbtn.cannot", "Windows can free at most {1} at the end of {0} now, and {2} is needed, so nothing is offered. Usually files that Windows cannot move are in the way: the page file, the hibernation file, restore points (System Protection). The program does not turn them off.",
                                  "Сейчас Windows может освободить в конце тома {0} не больше {1}, а нужно {2}, поэтому сжатие не предлагается. Обычно мешают файлы, которые Windows не может переместить: файл подкачки, файл гибернации, точки восстановления (защита системы). Программа их не отключает.");
            A("shrinkbtn.queryfail", "Windows did not say how far {0} can be shrunk: {1}", "Windows не сообщила, насколько можно сжать {0}: {1}");
            A("shrinkbtn.title", "Shrink volume {0}?", "Сжать том {0}?");
            A("shrinkbtn.body", "{0}\nVolume {1} now takes {2}, after shrinking {3} ({4} smaller).\n\nFiles are not deleted. The freed space stays unallocated, and the volume can be extended again in Disk Management (Extend Volume). Before changing partitions, a backup of important data is recommended.",
                                "{0}\nТом {1} сейчас {2}, после сжатия {3} (меньше на {4}).\n\nФайлы не удаляются. Освободившееся место останется нераспределённым, том можно снова расширить в «Управлении дисками» («Расширить том»). Перед изменением разделов рекомендуется сделать резервную копию важных данных.");
            A("shrinkbtn.ok", "Shrink {0}", "Сжать {0}");
            A("shrinkbtn.working", "Windows is shrinking {0}… This can take several minutes. Do not close the program or turn off the computer.",
                                   "Windows сжимает том {0}… Это может занять несколько минут. Не закрывайте программу и не выключайте компьютер.");
            A("shrinkbtn.done", "Volume {0} was shrunk: {1} → {2}. The copy was not started: start it when you are ready.",
                                "Том {0} сжат: {1} → {2}. Копирование не запущено: запустите его, когда будете готовы.");
            A("shrinkbtn.failed", "Volume {0} was not shrunk: {1}", "Том {0} не сжат: {1}");
            A("err.resize.status", "Windows refused ({0}, code {1}){2}", "Windows отказала ({0}, код {1}){2}");
            A("err.resize.nopart", "Windows does not list this partition", "Windows не показывает этот раздел");
            A("err.resize.changed", "the disk or the volume has changed since these numbers were shown", "диск или том изменились после того, как были показаны эти цифры");
            A("err.resize.readonly", "the partition is read-only", "раздел доступен только для чтения");
            A("err.resize.unsupported", "Windows can now free at most {0}", "сейчас Windows может освободить не больше {0}");
            A("shrink.table.table", "it is damaged or not recognised", "она повреждена или не распознана");
            A("shrink.table.hybrid", "it is a hybrid MBR", "это гибридная MBR");
            A("shrink.table.extended", "it has an extended partition", "в ней есть расширенный раздел");
            A("shrink.kind.unknown", "unknown", "неизвестно");
            A("shrink.why.notntfs", "only NTFS volumes can be made smaller", "уменьшать можно только тома NTFS");
            A("shrink.why.bitlocker", "it is encrypted with BitLocker", "он зашифрован BitLocker");
            A("shrink.why.dirty", "Windows has marked it for a disk check (run chkdsk /f)", "Windows пометила его для проверки диска (выполните chkdsk /f)");
            A("shrink.why.hiber", "Windows is hibernated on it (turn off fast startup and shut the computer down fully)", "на нём Windows в режиме гибернации (отключите быстрый запуск и выключите компьютер полностью)");
            A("shrink.why.log", "it was not closed cleanly (its journal holds unfinished changes)", "он закрыт некорректно (в журнале остались незавершённые изменения)");
            A("shrink.why.bad", "it has bad clusters", "на нём есть сбойные кластеры");
            A("shrink.why.meta", "its NTFS structures are unusual", "его структуры NTFS необычны");
            A("shrink.why.version", "its NTFS version is not supported", "его версия NTFS не поддерживается");
            A("shrink.why.bitmap", "its map of used clusters does not check out", "его карта занятых кластеров не сходится");
            A("shrink.why.unguarded", "it would be read without a snapshot or a lock", "он читался бы без снимка и без блокировки");
            A("shrink.why.full", "there is no free space at its end", "в его конце нет свободного места");
            A("shrink.why.notfound", "it is not on the disk", "его нет на диске");
            A("log.shrink.fit", "The partitions fit on the smaller target disk as they are; the empty space at the end of the source is not copied.",
                                "Разделы помещаются на меньший целевой диск без изменений; пустое место в конце исходного диска не копируется.");
            A("log.shrink.part", "Volume {0} will be smaller on the target disk: {1} → {2}.", "Том {0} на целевом диске будет меньше: {1} → {2}.");
            A("log.shrink.ntfs", "The NTFS file system of volume {0} was made smaller: {1} → {2}.", "Файловая система NTFS тома {0} уменьшена: {1} → {2}.");
            A("confirm.shrink", "The target disk is smaller than the source. Volume {0} will be smaller: {1} → {2}.", "Целевой диск меньше исходного. Том {0} будет меньше: {1} → {2}.");
            A("err.imageontarget", "The image file is stored on the target disk.", "Файл образа находится на целевом диске.");
            A("err.imageonsource", "The image cannot be saved onto the disk being erased.", "Нельзя сохранить образ на стираемый диск.");

            // T22: rescue mode and resume of a clone of a failing disk.
            A("err.rescue.media", "Read error on the source at {0} (Windows error {1}, offset {2}).", "Ошибка чтения источника на {0} (ошибка Windows {1}, смещение {2}).");
            A("log.rescue.start", "The source has a damaged area at {0}. Rescue mode: readable data is copied first, damaged areas are read again later.",
                                  "На источнике повреждённая область на {0}. Режим спасения: сначала копируются читаемые данные, повреждённые области читаются позже.");
            A("log.rescue.budget0", "Damaged areas are not read again (--rescue-budget 0).", "Повреждённые области повторно не читаются (--rescue-budget 0).");
            A("log.rescue.notable", "The start of the source cannot be read: the disk is copied sector for sector, its partitions are not enlarged.",
                                    "Начало источника не читается: диск копируется посекторно, разделы не расширяются.");
            A("log.rescue.pass2", "Reading the edges of damaged areas again: {0} in {1} areas.", "Повторное чтение краёв повреждённых областей: {0} в {1} областях.");
            A("log.rescue.pass3", "Reading what is left of damaged areas in small pieces: {0}.", "Дочитывание повреждённых областей небольшими частями: {0}.");
            A("log.rescue.budgetout", "The time limit for damaged areas ({0} min) is used up; what is left is written as zeros.",
                                      "Лимит времени на повреждённые области ({0} мин) исчерпан; оставшееся записывается нулями.");
            A("log.rescue.back", "The target is back. Copying goes on from the last confirmed point.", "Цель снова доступна. Копирование продолжается с последней подтверждённой точки.");
            A("log.rescue.saved", "Progress is saved. To continue, connect both disks and run the same clone with --resume (in the window: start the same clone again and choose Continue). Do not open the volumes of the target disk before resuming.",
                                  "Прогресс сохранён. Чтобы продолжить, подключите оба диска и запустите то же клонирование с --resume (в окне программы: запустите то же клонирование и выберите «Продолжить»). Не открывайте тома целевого диска до продолжения.");
            A("log.rescue.notsaved", "Progress could not be saved: this copy cannot be resumed and has to start over.", "Прогресс сохранить не удалось: это копирование нельзя продолжить, его придётся начать заново.");
            A("log.rescue.discarded", "This copy cannot be resumed: the state of the target is not known. Run the clone again from the start.",
                                      "Это копирование нельзя продолжить: состояние цели неизвестно. Запустите клонирование заново с начала.");
            A("log.rescue.lostfinal", "The target dropped out while the partition table was written at the end. This copy cannot be resumed; run the clone again from the start.",
                                      "Цель отключилась во время записи таблицы разделов в конце. Это копирование нельзя продолжить; запустите клонирование заново с начала.");
            A("log.rescue.allread", "All damaged areas were read in the end: nothing is lost.", "В итоге все повреждённые области прочитаны: ничего не потеряно.");
            A("log.rescue.budget", "Of these, {0} were not read because of the time limit (--rescue-budget).", "Из них {0} не прочитано из-за лимита времени (--rescue-budget).");
            A("log.rescue.list", "Unreadable areas (written as zeros on the target):", "Нечитаемые области (на цели записаны нулями):");
            A("log.rescue.item", "  offset {0}: {1} ({2} bytes)", "  смещение {0}: {1} ({2} байт)");
            A("log.rescue.itemvol", "  offset {0}: {1} ({2} bytes), volume {3}", "  смещение {0}: {1} ({2} байт), том {3}");
            A("log.rescue.more", "  ... and {0} more areas (all are in the map file)", "  ... и ещё {0} областей (все есть в файле карты)");
            A("log.rescue.map", "Map of the copy: {0}", "Карта копирования: {0}");
            A("log.rescue.resume", "Resuming the interrupted copy: {0} done, {1} left.", "Продолжение прерванного копирования: готово {0}, осталось {1}.");
            A("log.rescue.changedgo", "The source was changed since the copy was interrupted; continuing as requested (--resume-changed).",
                                      "Источник изменился после прерывания копирования; продолжение по запросу (--resume-changed).");
            A("log.rescue.verifyresume", "Write verification covers only what this run writes.", "Проверка записи охватывает только то, что записано в этом запуске.");
            A("warn.rescue.lost", "Data could not be read from the source: {0} ({1} bytes) in {2} areas, the largest {3}. These areas are zeros on the target.",
                                  "Часть данных источника не прочитана: {0} ({1} байт) в {2} областях, наибольшая {3}. На цели эти области заполнены нулями.");
            A("warn.rescue.inconsistent", "The copy may be inconsistent: the source was changed between the runs of this copy.",
                                          "Копия может быть несогласованной: источник изменился между запусками этого копирования.");
            A("warn.rescue.noflush", "The target does not confirm that written data is stored: progress cannot be saved, this copy cannot be resumed if it is interrupted.",
                                     "Цель не подтверждает сохранение записанных данных: прогресс не сохраняется, при прерывании это копирование нельзя будет продолжить.");
            A("warn.rescue.nomapfolder", "No folder outside the source disk can be written: progress of the rescue copy is not saved.",
                                         "Нет доступной для записи папки вне диска-источника: прогресс копирования в режиме спасения не сохраняется.");
            A("err.rescue.nothing", "There is no interrupted copy of this source to this target to resume.", "Нет прерванного копирования этого источника на эту цель, которое можно продолжить.");
            A("err.rescue.cannot", "The interrupted copy cannot be resumed: {0} Nothing was written.", "Прерванное копирование нельзя продолжить: {0} Ничего не записано.");
            A("err.rescue.changed", "The source was changed since the copy was interrupted, so the copy may come out inconsistent. Nothing was written. To continue anyway, add --resume-changed; or run the clone again from the start.",
                                    "Источник изменился после прерывания копирования, копия может получиться несогласованной. Ничего не записано. Чтобы всё же продолжить, добавьте --resume-changed; или запустите клонирование заново с начала.");
            A("err.rescue.notsame", "The target came back, but it could not be confirmed to be the same disk with this copy. Nothing more was written to it.",
                                    "Цель снова доступна, но не удалось подтвердить, что это тот же диск с этим копированием. Больше ничего на неё не записано.");
            A("err.rescue.noconfirmgone", "The target disconnected and no confirmed state of the copy exists: it cannot be continued.",
                                          "Цель отключилась, а подтверждённого состояния копирования нет: продолжить его нельзя.");
            A("rescue.why.target", "the target does not hold this copy any more (it was changed, or it is another disk).", "на цели больше нет этого копирования (она изменена или это другой диск).");
            A("rescue.why.source", "the source is not the disk that was being copied, or its start changed.", "источник — не тот диск, что копировался, или его начало изменилось.");
            A("rescue.why.options", "the options differ from the interrupted run (--grow).", "параметры отличаются от прерванного запуска (--grow).");
            A("rescue.why.head", "the saved data of the copy is missing or damaged.", "сохранённые данные копирования отсутствуют или повреждены.");
            A("cli.rescue", "Rescue mode (clone or backup of a failing disk): --rescue-budget N (minutes for failed reads, default 30; once it is used up, every further damaged area is skipped in large steps and nothing is read again; 0 = one pass with large skips, no repeated attempts); clone only: --resume (continue an interrupted copy; do not open the volumes of the target disk before that), --resume-changed (continue even if the source changed; the copy may then be inconsistent).",
                            "Режим спасения (клонирование или резервное копирование сбойного диска): --rescue-budget N (минут на неудачные чтения, по умолчанию 30; когда они исчерпаны, каждая следующая повреждённая область пропускается большими шагами и ничего не читается повторно; 0 = один проход с большими пропусками, без повторных попыток); только клонирование: --resume (продолжить прерванное копирование; до этого не открывайте тома целевого диска), --resume-changed (продолжить, даже если источник изменился; копия тогда может быть несогласованной).");
            // T23: snapshots and locks of a failing source.
            A("log.vss.resume", "Resuming a copy of a failing disk: no snapshots are made (a snapshot writes to the disk it protects). The volumes are locked instead, so no other program can use them until the job ends.",
                                "Продолжение копирования сбойного диска: снимки не создаются (снимок пишет на защищаемый диск). Вместо этого тома блокируются, и другие программы не смогут ими пользоваться до конца задания.");
            A("log.vss.dropped", "Rescue mode: the snapshot of volume {0} is deleted, so that nothing more is written to the failing disk. The rest of the volume is read directly.",
                                 "Режим спасения: снимок тома {0} удаляется, чтобы больше ничего не писалось на сбойный диск. Остальная часть тома читается напрямую.");
            A("log.vss.locked", "Volume {0} is locked until the end of the job: other programs cannot use it meanwhile.",
                                "Том {0} заблокирован до конца задания: другие программы пока не могут им пользоваться.");
            A("warn.vss.nolock", "Volume {0} could not be locked (it is in use): it is read while Windows may be writing to it, so its copy may be inconsistent.",
                                 "Том {0} не удалось заблокировать (он используется): он читается, пока Windows может в него писать, поэтому его копия может быть несогласованной.");
            A("warn.vss.mixed", "Volume {0} was read partly from a snapshot and partly directly from the disk: the copy of this volume may be inconsistent.",
                                "Том {0} прочитан частично из снимка, частично напрямую с диска: копия этого тома может быть несогласованной.");
            A("log.vss.requeued", "{0} that were taken for free space before the snapshot was deleted are in use now and are copied after all.",
                                  "{0}, которые до удаления снимка считались свободным местом, теперь заняты и всё же копируются.");
            A("err.rescue.changedsnap", "The source was changed since the copy was interrupted, so the copy may come out inconsistent. This is expected here: the first run read the volumes through snapshots while Windows kept writing to them. Nothing was written. To continue anyway, add --resume-changed; or run the clone again from the start.",
                                        "Источник изменился после прерывания копирования, копия может получиться несогласованной. Здесь это ожидаемо: первый запуск читал тома через снимки, пока Windows продолжал в них писать. Ничего не записано. Чтобы всё же продолжить, добавьте --resume-changed; или запустите клонирование заново с начала.");
            A("cli.exitcode3", "Exit code 3: the clone or backup finished, but some data could not be read (zeros in the copy) or the copy may be inconsistent.",
                               "Код выхода 3: клонирование или резервное копирование завершено, но часть данных не прочитана (в копии нули) или копия может быть несогласованной.");
            // T24: backup of a failing disk (rescue mode for an image).
            A("log.rescue.side", "The rest of the source is read into a temporary file next to the image (up to {0}), so that damaged areas can be read again later. The image is then written from it, and the file is deleted.",
                                 "Остаток источника читается во временный файл рядом с образом (до {0}), чтобы повреждённые области можно было прочитать повторно позже. Затем из него записывается образ, а файл удаляется.");
            A("log.rescue.toimage", "Writing the rest of the image from the data read.", "Запись остатка образа из прочитанных данных.");
            A("warn.rescue.noside", "Damaged areas could not be read again later: the drive of the image has no room for the temporary file of rescue mode ({0} needed, {1} free). Each damaged area was read only right away, within the time limit; what could not be read is zeros in the image.",
                                    "Повреждённые области нельзя было прочитать повторно позже: на диске образа нет места для временного файла режима спасения (нужно {0}, свободно {1}). Каждая повреждённая область читалась только сразу, в пределах лимита времени; непрочитанное записано в образ нулями.");
            A("warn.rescue.noside.create", "Damaged areas could not be read again later: the temporary file of rescue mode could not be created next to the image ({0}). Each damaged area was read only right away, within the time limit; what could not be read is zeros in the image.",
                                           "Повреждённые области нельзя было прочитать повторно позже: не удалось создать временный файл режима спасения рядом с образом ({0}). Каждая повреждённая область читалась только сразу, в пределах лимита времени; непрочитанное записано в образ нулями.");
            A("warn.rescue.lost.image", "Data could not be read from the source: {0} ({1} bytes) in {2} areas, the largest {3}. These areas are zeros in the image.",
                                        "Часть данных источника не прочитана: {0} ({1} байт) в {2} областях, наибольшая {3}. В образе эти области заполнены нулями.");
            A("log.rescue.list.image", "Unreadable areas (zeros in the image):", "Нечитаемые области (в образе заполнены нулями):");
            A("log.rescue.more.image", "  ... and {0} more areas (the diagnostic log lists up to 200)", "  ... и ещё {0} областей (журнал диагностики перечисляет до 200)");
            A("log.estimate.rescue", "The health of the source disk is bad: if it has damaged areas, rescue mode needs up to {0} more on the drive of the image for a temporary file.",
                                     "Состояние диска-источника плохое: если на нём есть повреждённые области, режиму спасения нужно ещё до {0} на диске образа для временного файла.");
            A("log.freewarn.rescue", "Warning: {0} has {1} free: enough for the image, but not for the image and the temporary file of rescue mode together ({2}). If the source has damaged areas, they can only be read once.",
                                     "Внимание: на {0} свободно {1}: для образа хватает, но не для образа вместе с временным файлом режима спасения ({2}). Если на источнике есть повреждённые области, их можно будет прочитать только один раз.");
            A("space.rescue", "The health of the source disk is bad. If it has damaged areas, rescue mode needs up to {0} more on {1} for a temporary file, and {1} has {2} free. Without that room damaged areas are read only once; the backup still finishes.",
                              "Состояние диска-источника плохое. Если на нём есть повреждённые области, режиму спасения нужно ещё до {0} на {1} для временного файла, а на {1} свободно {2}. Без этого места повреждённые области читаются только один раз; резервная копия всё равно будет создана.");
            A("space.line.rescue", " (bad health: up to {0} more for rescue mode)", " (плохое состояние: до {0} дополнительно для режима спасения)");

            // T25: the window and the command line for rescue mode and resume.
            A("cli.dataloss", "Finished with data loss: some data of the source could not be read (the areas are listed below).",
                              "Завершено с потерями данных: часть данных источника не прочитана (области перечислены ниже).");
            A("cli.inconsistent", "Finished, but the copy may be inconsistent (see the warnings below).",
                                  "Завершено, но копия может быть несогласованной (см. предупреждения ниже).");
            A("run.rescue.1", "Rescue mode, pass 1 of 3: reading what reads easily", "Режим спасения, проход 1 из 3: читается то, что читается легко");
            A("run.rescue.2", "Rescue mode, pass 2 of 3: narrowing damaged areas", "Режим спасения, проход 2 из 3: сужение повреждённых областей");
            A("run.rescue.3", "Rescue mode, pass 3 of 3: last attempts", "Режим спасения, проход 3 из 3: последние попытки");
            A("run.rescue.4", "Rescue mode: writing the image", "Режим спасения: запись образа");
            A("run.rescue.damage", "Not read so far: {0} in {1} areas", "Пока не прочитано: {0}, областей: {1}");
            A("run.dataloss", "Finished with data loss", "Завершено с потерями данных");
            A("run.inconsistent", "Finished, the copy may be inconsistent", "Завершено, копия может быть несогласованной");
            A("run.rescue.lost", "Not read: {0} in {1} areas. These areas are zeros in the copy.", "Не прочитано: {0}, областей: {1}. В копии эти области заполнены нулями.");
            A("run.rescue.lost.image", "Not read: {0} in {1} areas. These areas are zeros in the image.", "Не прочитано: {0}, областей: {1}. В образе эти области заполнены нулями.");
            A("opt.rescuebudget", "Minutes for damaged areas", "Минут на повреждённые области");
            A("hint.rescuebudget", "Matters only if the source disk has damaged areas (rescue mode). Everything readable is copied first; then damaged areas are read again for up to this many minutes in total. 0: they are not read again (fastest, more data may be lost). A disk without read errors is not affected.",
                                   "Важно, только если на диске-источнике есть повреждённые области (режим спасения). Сначала копируется всё, что читается; затем повреждённые области читаются повторно не дольше этого числа минут в сумме. 0: повторно не читаются (быстрее, но можно потерять больше данных). Диск без ошибок чтения это не затрагивает.");
            A("val.rescuebudget", "Enter the minutes for damaged areas as a whole number from 0 to 100000 (0: damaged areas are not read again).",
                                  "Укажите минуты на повреждённые области целым числом от 0 до 100000 (0: повреждённые области повторно не читаются).");
            A("resume.title", "Continue the unfinished copy?", "Продолжить незавершённое копирование?");
            A("resume.body", "An unfinished copy of this disk to this target was found: {0} is done, {1} left. Continuing does not read again what is already copied.\n\nDo not open the volumes of the target disk before continuing. \"Start over\" erases the target and copies everything from the beginning.",
                             "Найдено незавершённое копирование этого диска на эту цель: готово {0}, осталось {1}. Продолжение не читает заново то, что уже скопировано.\n\nНе открывайте тома целевого диска до продолжения. «Начать заново» сотрёт цель и скопирует всё с начала.");
            A("resume.continue", "Continue", "Продолжить");
            A("resume.restart", "Start over", "Начать заново");
            A("resume.changed.title", "The source has changed since the copy was interrupted", "Источник изменился после прерывания копирования");
            A("resume.changed.body", "The source disk was written to after the copy was interrupted ({0} is done, {1} left). If you continue, the copy may come out inconsistent: what is already copied and what is copied now come from different states of the source.",
                                     "На диск-источник что-то записывалось после прерывания копирования (готово {0}, осталось {1}). Если продолжить, копия может получиться несогласованной: уже скопированное и копируемое сейчас относятся к разным состояниям источника.");
            A("resume.changed.snap", "That is expected here: the first run read the volumes through snapshots while Windows kept writing to them.",
                                     "Здесь это ожидаемо: первый запуск читал тома через снимки, пока Windows продолжал в них писать.");
            A("resume.changed.safe", "Starting over is the safe choice.", "Безопаснее начать заново.");
            A("resume.anyway", "Continue anyway", "Всё равно продолжить");
            A("val.partsbusy", "Waiting for the Partitions page to finish reading disks… try again in a moment.", "Страница «Разделы» ещё читает диски… повторите через мгновение.");
            A("resume.checking", "Looking for an unfinished copy…", "Поиск незавершённого копирования…");
            // T27: anonymous usage statistics
            A("opt.stats", "Send anonymous usage statistics", "Отправлять анонимную статистику использования");
            A("hint.stats", "Sent when the program starts: a random installation number (not the one of error reports), the program version, the Windows version and edition, the interface language. Sent once after each operation: its kind (backup, restore, clone, check), the result (done, done with data loss, failed, cancelled, disk disconnected, crash), the error code if there is one, and short technical flags (error type, options that were on, bus type such as USB or NVMe, roughly how much data could not be read). Never sent: disk, file or folder names, volume labels, serial numbers, disk models, sizes, user or computer name, message texts. The server stores no IP addresses. Sent from the first start; switch it off here. On the command line: --no-stats, or the environment variable DISKDUPLICATOR_NO_STATS=1.",
                              "Отправляется при запуске программы: случайный номер установки (не тот, что у отчётов об ошибках), версия программы, версия и редакция Windows, язык интерфейса. После каждой операции отправляется один раз: её вид (копия, восстановление, клонирование, проверка), результат (готово, готово с потерей данных, ошибка, отмена, диск отключился, сбой программы), код ошибки, если он есть, и короткие технические пометки (тип ошибки, включённые параметры, тип шины, например USB или NVMe, примерно сколько данных не удалось прочитать). Никогда не отправляются: имена дисков, файлов и папок, метки томов, серийные номера, модели и размеры дисков, имя пользователя и компьютера, тексты сообщений. Сервер не хранит IP-адреса. Отправляется с первого запуска; отключить можно здесь. В командной строке: --no-stats или переменная среды DISKDUPLICATOR_NO_STATS=1.");
            A("hint.resetid.stats", "The number of the usage statistics is reset too.", "Номер статистики использования тоже сбрасывается.");
            // T26: audit A2 of rescue mode (snapshot rule, names of volumes, stop message of the window).
            A("log.vss.bad", "The health of the source disk is bad: its volumes are locked instead of getting snapshots (a snapshot writes to the disk it protects), so no other program can use them until the job ends. A volume that cannot be locked gets a snapshot as usual.",
                             "Состояние диска-источника плохое: вместо снимков тома блокируются (снимок пишет на защищаемый диск), и другие программы не смогут ими пользоваться до конца задания. Том, который не удаётся заблокировать, получает снимок как обычно.");
            A("log.vss.nolocksnap", "Volume {0} cannot be locked (it is in use): a snapshot of it is made instead.",
                                    "Том {0} не удаётся заблокировать (он используется): вместо этого создаётся его снимок.");
            A("log.vss.kept", "Rescue mode: volume {0} cannot be locked (it is in use), so its snapshot is kept and the volume is still read from it.",
                              "Режим спасения: том {0} не удаётся заблокировать (он используется), поэтому его снимок сохраняется и том по-прежнему читается из него.");
            A("vol.at", "at offset {0}", "по смещению {0}");
            A("vol.some", "of the source disk", "диска-источника");
            A("log.rescue.saved.window", "Progress is saved. To continue later, connect both disks and start the same clone again: the program offers to continue the copy. Do not open the volumes of the target disk before that.",
                                         "Прогресс сохранён. Чтобы продолжить позже, подключите оба диска и снова запустите то же клонирование: программа предложит продолжить копирование. До этого не открывайте тома целевого диска.");
            // T29: audit A3 of rescue mode (volumes copied across runs, the volume that holds the image of a backup).
            A("warn.vss.across.snap", "Volume {0} was copied partly in an earlier run of this copy, from a snapshot, and partly now: the copy of this volume may be inconsistent.",
                                      "Том {0} скопирован частично в предыдущем запуске этого копирования (из снимка), частично сейчас: копия этого тома может быть несогласованной.");
            A("warn.vss.across.live", "Volume {0} was copied partly in an earlier run of this copy, without protection (neither locked nor from a snapshot), and partly now: the copy of this volume may be inconsistent.",
                                      "Том {0} скопирован частично в предыдущем запуске этого копирования (без защиты: без блокировки и без снимка), частично сейчас: копия этого тома может быть несогласованной.");
            // T30: audit A4 (a copy resumed more than once).
            A("warn.vss.across.later", "Volume {0} was copied partly from a snapshot in an earlier run of this copy and partly in a later run: the copy of this volume may be inconsistent.",
                                       "Том {0} скопирован частично из снимка в одном из предыдущих запусков этого копирования, частично в более позднем запуске: копия этого тома может быть несогласованной.");
            A("warn.vss.earlier.live", "Volume {0} was read in an earlier run of this copy without protection (neither locked nor from a snapshot): the copy of this volume may be inconsistent.",
                                       "Том {0} читался в предыдущем запуске этого копирования без защиты (без блокировки и без снимка): копия этого тома может быть несогласованной.");
            // T31: rescue mode with snapshots off.
            A("warn.vss.novss.before", "Volume {0} is locked now that rescue mode has started, but part of it was read before without protection (snapshots are off): the copy of this volume may be inconsistent.",
                                       "Том {0} заблокирован с началом режима спасения, но часть его до этого читалась без защиты (снимки выключены): копия этого тома может быть несогласованной.");
            A("log.vss.targetsnap", "Volume {0} holds the image of this backup, so it is not locked: a snapshot of it is made instead.",
                                    "Том {0} содержит образ этой резервной копии, поэтому он не блокируется: вместо этого создаётся его снимок.");
            A("log.vss.kept.target", "Rescue mode: volume {0} holds the image of this backup, so it is not locked: its snapshot is kept and the volume is still read from it.",
                                     "Режим спасения: том {0} содержит образ этой резервной копии, поэтому он не блокируется: его снимок сохраняется и том по-прежнему читается из него.");
            AddPartStrings();
            AddUsbFetchStrings();
            AddUsbPlanStrings();
            AddUsbWriteStrings();
            AddUsbUiStrings();
        }

        // ---------------------------------------------------------------- Partitions page (T17)

        /// <summary>
        /// Reason or check text for a code of PartPlan / PartLayout: the localized text, or the English text from the model when the code has no key.
        /// </summary>
        public static string Code(string code, string english)
        {
            string[] v;
            if (code != null && d.TryGetValue("partcode." + code, out v)) return v[Ru ? 1 : 0];
            return english ?? code ?? "";
        }

        static void AddPartStrings()
        {
            A("nav.parts", "Partitions", "Разделы");
            A("title.parts", "Partitions", "Разделы");
            A("sub.parts", "The partition tables of your disks and a plan of changes on a virtual copy. Pick a partition on the map, add operations to the queue, then check and simulate them.",
                           "Таблицы разделов ваших дисков и план изменений на виртуальной копии. Выберите раздел на карте, добавьте операции в очередь, затем проверьте и смоделируйте их.");
            A("part.banner", "Preview mode: physical disks are not changed", "Режим предварительного просмотра: физические диски не изменяются");
            A("part.loading", "Reading partition tables…", "Чтение таблиц разделов…");
            A("part.refresh", "Refresh disks", "Обновить диски");
            A("part.readfail", "This disk could not be read.", "Этот диск не удалось прочитать.");

            // disk card
            A("part.style", "Style", "Стиль");
            A("part.style.Gpt", "GPT", "GPT");
            A("part.style.Mbr", "MBR", "MBR");
            A("part.style.Raw", "RAW", "RAW");
            A("part.style.Unknown", "unknown", "неизвестно");
            A("part.style.whole", "no table, {0} on the whole disk", "без таблицы, {0} на всём диске");
            A("part.style.rawdata", "no table, unknown data", "без таблицы, неизвестные данные");
            A("part.sectors", "Sectors: {0} logical / {1} physical", "Секторы: {0} логический / {1} физический");
            A("part.health", "Health {0}%", "Состояние {0}%");
            A("part.health.unknown", "Health unknown", "Состояние неизвестно");
            A("part.issues.none", "No problems found in the partition table", "Проблем в таблице разделов не найдено");
            A("part.issues.sum", "Errors: {0}, warnings: {1}, notes: {2}", "Ошибок: {0}, предупреждений: {1}, заметок: {2}");
            A("part.issues.more", "…and {0} more", "…и ещё {0}");
            A("part.disk.select", "Operations for the whole disk", "Операции с диском целиком");

            // map
            A("part.map.now", "Now", "Сейчас");
            A("part.map.after", "After the planned operations", "После запланированных операций");
            A("part.leg.system", "System, protected", "Системный, защищённый");
            A("part.leg.data", "Data", "Данные");
            A("part.leg.other", "Other system, read-only", "Другая система, только чтение");
            A("part.leg.unknown", "Unknown", "Неизвестно");
            A("part.leg.free", "Unallocated", "Не распределено");
            A("part.free", "Unallocated", "Не распределено");
            A("part.system", "system", "системный");
            A("part.free.short", "Free", "Свободно");
            A("part.protected", "protected", "защищён");
            A("part.rawdisk", "Not initialized", "Не инициализирован");
            A("part.rawdisk.data", "Unknown data, no partition table", "Неизвестные данные без таблицы разделов");
            A("part.rawdisk.fs", "{0} on the whole disk, no partition table", "{0} на всём диске, без таблицы разделов");
            A("part.nomap", "No partitions to show", "Разделов для показа нет");
            A("part.partno", "partition {0}", "раздел {0}");
            A("part.created", "new", "новый");
            A("part.short.Efi", "EFI", "EFI");
            A("part.short.Msr", "MSR", "MSR");
            A("part.short.Recovery", "Recovery", "Восстан.");
            A("part.short.Oem", "OEM", "OEM");
            A("part.short.BiosBoot", "BIOS", "BIOS");
            A("part.short.LinuxData", "Linux", "Linux");
            A("part.short.LinuxSwap", "Swap", "Swap");
            A("part.short.LinuxLvm", "LVM", "LVM");
            A("part.short.LinuxRaid", "RAID", "RAID");
            A("part.short.Apple", "Apple", "Apple");
            A("part.short.Dynamic", "Dynamic", "Динамич.");
            A("part.short.StorageSpaces", "Spaces", "Пространства");
            A("part.short.Extended", "Extended", "Расширенный");

            // details
            A("part.d.kind", "Type", "Тип");
            A("part.d.fs", "File system", "Файловая система");
            A("part.d.letter", "Drive letter", "Буква диска");
            A("part.d.label", "Label", "Метка");
            A("part.d.offset", "Offset", "Смещение");
            A("part.d.size", "Size", "Размер");
            A("part.d.aligned", "Aligned to 1 MB", "Выровнен по 1 МБ");
            A("part.d.protect", "Protection", "Защита");
            A("part.d.name", "Name", "Имя");
            A("part.d.table", "Table slot", "Номер в таблице");
            A("part.d.yes", "yes", "да");
            A("part.d.no", "no", "нет");
            A("part.d.unknown", "unknown", "неизвестно");
            A("part.d.none", "none", "нет");
            A("part.d.notprot", "not protected", "не защищён");
            A("part.d.protunknown", "unknown, treated as protected", "неизвестно, считается защищённым");
            A("part.d.free.title", "Unallocated space", "Не распределённое место");
            A("part.d.free.ext.title", "Unallocated space in the extended container", "Не распределённое место в расширенном разделе");
            A("part.d.disk.title", "Whole disk", "Диск целиком");
            A("part.d.part.title", "Partition {0}", "Раздел {0}");
            A("part.d.hidden", "hidden", "скрыт");
            A("part.d.active", "active", "активный");
            A("part.kind.Unknown", "Unknown type", "Неизвестный тип");
            A("part.kind.Efi", "EFI system partition", "Системный раздел EFI");
            A("part.kind.Msr", "Microsoft reserved (MSR)", "Зарезервировано Microsoft (MSR)");
            A("part.kind.Recovery", "Windows recovery", "Среда восстановления Windows");
            A("part.kind.Oem", "OEM / vendor utility", "Служебный раздел производителя");
            A("part.kind.BasicData", "Windows data", "Данные Windows");
            A("part.kind.LinuxData", "Linux data", "Данные Linux");
            A("part.kind.LinuxSwap", "Linux swap", "Раздел подкачки Linux");
            A("part.kind.LinuxLvm", "Linux LVM", "Linux LVM");
            A("part.kind.LinuxRaid", "Linux RAID", "Linux RAID");
            A("part.kind.BiosBoot", "BIOS boot (GRUB)", "Загрузочный раздел BIOS (GRUB)");
            A("part.kind.Extended", "Extended container", "Расширенный раздел (контейнер)");
            A("part.kind.Dynamic", "Windows dynamic disk", "Динамический диск Windows");
            A("part.kind.StorageSpaces", "Storage Spaces", "Дисковые пространства");
            A("part.kind.Apple", "Apple (HFS+ / APFS)", "Apple (HFS+ / APFS)");
            A("part.kind.GptProtective", "GPT protective", "Защитный раздел GPT");
            A("part.fs.Unknown", "unknown", "неизвестно");
            A("part.fs.Raw", "unformatted (RAW)", "не отформатирован (RAW)");
            A("part.fs.UnknownData", "unknown contents", "неизвестное содержимое");

            // operations
            A("part.ops", "Operations", "Операции");
            A("part.ops.pick", "Click a partition or unallocated space on the map to see what can be done with it.", "Нажмите на раздел или свободное место на карте, чтобы увидеть доступные операции.");
            A("part.ops.later", "Move, merge, split, copy, extend from a neighbour and MBR/GPT conversion are not available in this version.",
                                "Перемещение, объединение, разделение, копирование, расширение за счёт соседа и преобразование MBR/GPT в этой версии недоступны.");
            A("part.ops.none", "No operations are available here.", "Здесь нет доступных операций.");
            A("part.op.CreatePartition", "Create partition…", "Создать раздел…");
            A("part.op.DeletePartition", "Delete", "Удалить");
            A("part.op.Format", "Format…", "Форматировать…");
            A("part.op.Shrink", "Shrink…", "Уменьшить…");
            A("part.op.Extend", "Extend…", "Увеличить…");
            A("part.op.SetLabel", "Change label…", "Изменить метку…");
            A("part.op.SetLetter", "Assign letter…", "Назначить букву…");
            A("part.op.RemoveLetter", "Remove letter", "Убрать букву");
            A("part.op.SetActive", "Make active", "Сделать активным");
            A("part.op.Hide", "Hide", "Скрыть");
            A("part.op.Unhide", "Show", "Показать");
            A("part.op.InitializeDisk", "Initialize disk…", "Инициализировать диск…");
            A("part.op.Move", "Move", "Переместить");
            A("part.op.Merge", "Merge", "Объединить");
            A("part.op.Split", "Split", "Разделить");
            A("part.op.CopyPartition", "Copy", "Копировать");
            A("part.op.ConvertMbrToGpt", "Convert MBR to GPT", "Преобразовать MBR в GPT");
            A("part.op.ConvertGptToMbr", "Convert GPT to MBR", "Преобразовать GPT в MBR");
            A("part.op.ExtendFromNeighbour", "Extend from a neighbour", "Расширить за счёт соседа");
            A("part.op.DeleteExtended", "Delete the container", "Удалить контейнер");

            A("part.f.newsize", "New size", "Новый размер");
            A("part.f.size", "Size", "Размер");
            A("part.f.now", "Now: {0}", "Сейчас: {0}");
            A("part.f.maxinfo", "Up to {0}", "Не более {0}");
            A("part.f.max", "Maximum", "Максимум");
            A("part.f.mb", "MB", "МБ");
            A("part.f.gb", "GB", "ГБ");
            A("part.f.bytes", "bytes", "байт");
            A("part.f.fs", "File system", "Файловая система");
            A("part.f.nofmt", "Do not format", "Не форматировать");
            A("part.f.label", "Label", "Метка");
            A("part.f.letter", "Letter", "Буква");
            A("part.f.style", "Partition style", "Стиль разделов");
            A("part.f.add", "Add to queue", "Добавить в очередь");
            A("part.f.cancel", "Cancel", "Отмена");
            A("part.f.refused", "Not added: {0}", "Не добавлено: {0}");
            A("part.f.dataloss", "All data in this partition will be lost.", "Все данные в этом разделе будут потеряны.");
            A("part.f.noletter", "No free letters left.", "Свободных букв нет.");

            // queue
            A("part.q.title", "Operation queue", "Очередь операций");
            A("part.q.empty", "No operations yet. Choose a partition and an operation; the result appears on the map under \"After\".",
                              "Операций пока нет. Выберите раздел и операцию; результат появится на карте «После».");
            A("part.q.risk", "Total risk: {0}", "Общий риск: {0}");
            A("part.q.undo", "Undo", "Отменить");
            A("part.q.redo", "Redo", "Повторить");
            A("part.q.undoall", "Undo all", "Отменить все");
            A("part.q.check", "Check", "Проверить");
            A("part.q.simulate", "Simulate", "Симулировать");
            A("part.q.apply", "Apply", "Применить");
            A("part.q.apply.off", "Writing to disks is enabled in the next version, after tests on virtual disks", "Запись на диск включается в следующей версии после тестов на виртуальных дисках");
            A("part.risk.Info", "Info", "Информация");
            A("part.risk.Low", "Low", "Низкий");
            A("part.risk.Elevated", "Elevated", "Повышенный");
            A("part.risk.Critical", "Critical", "Критический");
            A("part.risk.Forbidden", "Forbidden", "Запрещено");

            // queue lines: {0} the partition, {1}.. parameters
            A("part.opd.CreatePartition", "Create a partition of {1} at {0}", "Создать раздел {1} со смещением {0}");
            A("part.opd.DeletePartition", "Delete {0}", "Удалить {0}");
            A("part.opd.Format", "Format {0} as {1}", "Форматировать {0} в {1}");
            A("part.opd.Format.label", "Format {0} as {1}, label \"{2}\"", "Форматировать {0} в {1}, метка «{2}»");
            A("part.opd.Shrink", "Shrink {0} to {1}", "Уменьшить {0} до {1}");
            A("part.opd.Extend", "Extend {0} to {1}", "Увеличить {0} до {1}");
            A("part.opd.SetLabel", "Set the label of {0} to \"{1}\"", "Изменить метку {0} на «{1}»");
            A("part.opd.SetLetter", "Assign letter {1} to {0}", "Назначить {0} букву {1}");
            A("part.opd.RemoveLetter", "Remove the letter of {0}", "Убрать букву у {0}");
            A("part.opd.SetActive", "Make {0} active", "Сделать {0} активным");
            A("part.opd.Hide", "Hide {0}", "Скрыть {0}");
            A("part.opd.Unhide", "Show {0}", "Показать {0}");
            A("part.opd.InitializeDisk", "Initialize the disk as {0}", "Инициализировать диск как {0}");
            A("part.opd.other", "{0}", "{0}");

            // results
            A("part.r.checking", "Checking the disk…", "Проверка диска…");
            A("part.r.check.title", "Safety checks", "Проверки безопасности");
            A("part.r.sim.title", "Simulation", "Симуляция");
            A("part.r.passed", "passed", "пройдена");
            A("part.r.failed", "failed", "не пройдена");
            A("part.r.cannot", "cannot check", "проверить нельзя");
            A("part.r.verdict.Failed", "Blocked: some checks failed or could not be done.", "Заблокировано: часть проверок не пройдена или не выполнена.");
            A("part.r.verdict.NotEnabled", "All checks passed, but writing is not enabled in this version.", "Все проверки пройдены, но запись в этой версии не включена.");
            A("part.r.verdict.Ok", "Ready to write.", "Можно записывать.");
            A("part.r.sim.ok", "The simulation finished without errors.", "Симуляция выполнена без ошибок.");
            A("part.r.sim.bad", "The simulation found problems.", "Симуляция нашла проблемы.");
            A("part.r.step.ok", "ok", "выполнимо");
            A("part.r.step.bad", "refused", "отказ");
            A("part.r.step.size", "{0} → {1}", "{0} → {1}");
            A("part.r.result", "Checks on the resulting layout", "Проверки итоговой раскладки");
            A("part.r.pre", "Before writing, the program would require:", "Перед записью программа потребовала бы:");
            A("part.r.risk", "Risk {0}", "Риск: {0}");
            A("part.r.checkfail", "The check could not be done: {0}", "Проверку выполнить не удалось: {0}");
            A("part.loadfail", "The disks could not be read: {0}", "Не удалось прочитать диски: {0}");

            // codes: reasons and checks of the planner (PartPlan.cs)
            A("partcode.active.already", "The partition is already active.", "Раздел уже активен.");
            A("partcode.active.boot-disk", "The active partition of the disk Windows boots from cannot be changed.", "Активный раздел диска, с которого загружается Windows, менять нельзя.");
            A("partcode.active.mbr-only", "Only MBR disks have an active partition.", "Активный раздел бывает только на дисках MBR.");
            A("partcode.active.not-primary", "Only a primary partition can be active.", "Активным может быть только основной раздел.");
            A("partcode.context.missing", "There is no partition layout to work with.", "Нет данных о разделах диска.");
            A("partcode.create.misaligned", "A new partition starts on a 1 MB boundary.", "Новый раздел начинается на границе 1 МБ.");
            A("partcode.create.not-free", "The new partition must lie in unallocated space.", "Новый раздел должен находиться в не распределённом месте.");
            A("partcode.create.style", "New partitions need a GPT or MBR table.", "Для новых разделов нужна таблица GPT или MBR.");
            A("partcode.disk.dynamic", "Dynamic disks are read-only here.", "Динамические диски здесь доступны только для чтения.");
            A("partcode.disk.hybrid-mbr", "Disks with a hybrid MBR are read-only here.", "Диски с гибридным MBR здесь доступны только для чтения.");
            A("partcode.disk.job-running", "A backup, restore or clone is running; partitions cannot be changed meanwhile.", "Идёт копирование, восстановление или клонирование; пока оно не закончится, менять разделы нельзя.");
            A("partcode.disk.not-initialized", "The disk has no partition table; it can only be initialized.", "На диске нет таблицы разделов: его можно только инициализировать.");
            A("partcode.disk.offline", "The disk must be online.", "Диск должен быть в состоянии «В сети».");
            A("partcode.disk.read-only", "The disk must not be read-only.", "Диск не должен быть доступен только для чтения.");
            A("partcode.disk.storage-spaces", "Storage Spaces members are read-only here.", "Диски из дисковых пространств здесь доступны только для чтения.");
            A("partcode.disk.style-unknown", "The partition style of the disk is not known.", "Стиль разделов диска неизвестен.");
            A("partcode.disk.superfloppy", "One file system covers the whole disk and there is no partition table; such a disk is read-only here.", "Весь диск занимает одна файловая система без таблицы разделов; такой диск здесь доступен только для чтения.");
            A("partcode.disk.foreign-container", "The disk holds LVM or RAID members or a BitLocker or LUKS container; the whole disk is read-only here.", "На диске есть тома LVM или RAID либо контейнер BitLocker или LUKS; весь диск здесь доступен только для чтения.");
            A("partcode.disk.unknown-data", "There is no partition table, but the disk is not empty: it holds data of an unknown kind.", "Таблицы разделов нет, но диск не пуст: на нём есть данные неизвестного вида.");
            A("partcode.dryrun.internal", "Internal error in the simulation.", "Внутренняя ошибка симуляции.");
            A("partcode.dryrun.not-applied", "The model could not apply this operation.", "Модель не смогла выполнить эту операцию.");
            A("partcode.extend.beyond-free", "A partition can grow only to the end of the unallocated space right after it.", "Раздел можно увеличить только до конца свободного места сразу после него.");
            A("partcode.extend.no-adjacent-free", "There must be unallocated space directly after the partition.", "Сразу после раздела должно быть не распределённое место.");
            A("partcode.extend.not-larger", "The new size must be larger than the current one.", "Новый размер должен быть больше текущего.");
            A("partcode.format.cluster", "This cluster size is not supported by the file system.", "Файловая система не поддерживает такой размер кластера.");
            A("partcode.format.fat16-too-large", "FAT16 holds up to 4 GB only.", "FAT16 вмещает не более 4 ГБ.");
            A("partcode.format.fat32-too-large", "Windows formats FAT32 only up to 32 GB.", "Windows форматирует в FAT32 только разделы до 32 ГБ.");
            A("partcode.format.fs-unsupported", "Only NTFS, FAT32, exFAT, FAT16 and ReFS are possible.", "Можно только NTFS, FAT32, exFAT, FAT16 и ReFS.");
            A("partcode.format.no-target", "The partition is too small for a file system.", "Раздел слишком мал для файловой системы.");
            A("partcode.format.too-large", "The partition is larger than this file system can hold.", "Раздел больше, чем может вместить эта файловая система.");
            A("partcode.format.too-small", "The partition is too small for this file system.", "Раздел слишком мал для этой файловой системы.");
            A("partcode.fs.extend-unsupported", "Only NTFS and ReFS can be extended.", "Увеличить можно только NTFS и ReFS.");
            A("partcode.fs.read-only", "Linux file systems, swap, BitLocker and LUKS are only recognized and stay read-only.", "Файловые системы Linux, swap, BitLocker и LUKS только распознаются и остаются доступными только для чтения.");
            A("partcode.fs.shrink-unsupported", "Only NTFS can be shrunk.", "Уменьшить можно только NTFS.");
            A("partcode.fs.unknown", "The contents of the partition could not be identified.", "Содержимое раздела определить не удалось.");
            A("partcode.gpt.table-full", "The GPT has no free entry for a new partition.", "В таблице GPT нет свободной записи для нового раздела.");
            A("partcode.hide.already", "The partition is already hidden.", "Раздел уже скрыт.");
            A("partcode.hide.mbr-type", "This MBR partition type has no hidden variant.", "У этого типа раздела MBR нет скрытого варианта.");
            A("partcode.init.mbr-too-large", "MBR cannot address this disk (more than 2^32 sectors); use GPT.", "MBR не может адресовать такой диск (больше 2^32 секторов); используйте GPT.");
            A("partcode.init.not-raw", "Only a disk without a partition table can be initialized.", "Инициализировать можно только диск без таблицы разделов.");
            A("partcode.init.protected-disk", "The disk is needed by the running Windows.", "Диск нужен работающей Windows.");
            A("partcode.init.style", "Choose GPT or MBR.", "Выберите GPT или MBR.");
            A("partcode.init.too-small", "The disk is too small for a partition table.", "Диск слишком мал для таблицы разделов.");
            A("partcode.init.has-data", "The disk is not empty: a file system, a container or unknown data was found on it.", "Диск не пуст: на нём найдена файловая система, контейнер или неизвестные данные.");
            A("partcode.init.read-failed", "Some sectors of the disk could not be read, so it cannot be shown to be empty.", "Часть секторов диска не читается, поэтому нельзя убедиться, что он пуст.");
            A("partcode.label.fs-unsupported", "Only NTFS, ReFS, FAT and exFAT volumes have a label.", "Метку имеют только тома NTFS, ReFS, FAT и exFAT.");
            A("partcode.label.invalid", "The label does not fit the file system (NTFS and ReFS: 32 characters, exFAT: 15, FAT: 11; no reserved characters).", "Метка не подходит для файловой системы (NTFS и ReFS: 32 символа, exFAT: 15, FAT: 11; без запрещённых символов).");
            A("partcode.letter.fs-unsupported", "Only Windows volumes get a drive letter.", "Букву диска получают только тома Windows.");
            A("partcode.letter.in-use", "This drive letter is already in use.", "Эта буква диска уже занята.");
            A("partcode.letter.invalid", "The drive letter must be one of C to Z.", "Буква диска должна быть от C до Z.");
            A("partcode.letter.none", "The volume has no drive letter.", "У тома нет буквы диска.");
            A("partcode.letter.same", "The volume already has this letter.", "У тома уже есть эта буква.");
            A("partcode.mbr.logical-limit", "There are too many logical partitions.", "Слишком много логических разделов.");
            A("partcode.mbr.over-2tib", "On MBR a partition must end within the first 2 TB (2^32 sectors).", "На MBR раздел должен заканчиваться в пределах первых 2 ТБ (2^32 секторов).");
            A("partcode.mbr.primary-limit", "MBR holds at most 4 primary partitions (the extended container counts as one).", "В MBR не больше 4 основных разделов (расширенный раздел считается за один).");
            A("partcode.op.missing", "No operation was given.", "Операция не задана.");
            A("partcode.op.unknown", "Unknown operation.", "Неизвестная операция.");
            A("partcode.part.extended", "The extended container can only be deleted, and only when it is empty.", "Расширенный раздел можно только удалить, и только пустой.");
            A("partcode.part.extended-not-empty", "The extended container still holds logical partitions.", "В расширенном разделе остались логические разделы.");
            A("partcode.part.foreign-kind", "Only Windows data partitions can be changed; Linux, Apple and unknown types are read-only.", "Менять можно только разделы данных Windows; разделы Linux, Apple и неизвестных типов доступны только для чтения.");
            A("partcode.part.invalid", "The partition must lie inside the disk.", "Раздел должен находиться внутри диска.");
            A("partcode.part.protected-kind", "EFI system, Microsoft reserved, recovery, OEM and BIOS boot partitions are protected.", "Системные разделы EFI, MSR, раздел восстановления, служебные разделы производителя и загрузочные разделы BIOS защищены.");
            A("partcode.plan.cannot-apply", "The operation cannot be applied to the planned layout.", "Операцию нельзя применить к запланированной раскладке.");
            A("partcode.plan.empty", "The plan must contain at least one operation.", "В плане должна быть хотя бы одна операция.");
            A("partcode.plan.steps", "Every operation must pass its checks on the state it meets.", "Каждая операция должна проходить проверки на том состоянии диска, которое ей достанется.");
            A("partcode.pre.backup", "A verified image of the whole disk on another physical disk is required.", "Нужен проверенный образ всего диска на другом физическом диске.");
            A("partcode.pre.backup-recommended", "An image of the disk on another physical disk is recommended.", "Рекомендуется образ диска на другом физическом диске.");
            A("partcode.pre.confirm-text", "The confirmation text must be typed by hand.", "Текст подтверждения нужно набрать вручную.");
            A("partcode.pre.health", "The health of the disk is bad: make an image of it first.", "Состояние диска плохое: сначала сделайте его образ.");
            A("partcode.pre.not-enabled", "Writing these operations to a disk is not enabled in this version; the plan can only be simulated.", "Запись этих операций на диск в этой версии не включена; план можно только смоделировать.");
            A("partcode.pre.recheck", "Right before writing, the disk is read again: its identity and the partition table must still match this plan.", "Прямо перед записью диск читается заново: его идентичность и таблица разделов должны по-прежнему соответствовать плану.");
            A("partcode.pre.supported-size", "Windows' smallest possible size for the volume is checked before shrinking.", "Перед уменьшением проверяется наименьший размер тома, который допускает Windows.");
            A("partcode.result.alignment", "New partitions start on 1 MB and end on a physical sector.", "Новые разделы начинаются на границе 1 МБ и заканчиваются на границе физического сектора.");
            A("partcode.result.bounds", "Every partition lies inside the disk and the usable area of the table.", "Каждый раздел лежит внутри диска и рабочей области таблицы.");
            A("partcode.result.fs-size", "Every changed volume is within the size limits of its file system.", "Каждый изменённый том укладывается в предельные размеры своей файловой системы.");
            A("partcode.result.gpt-entries", "Every GPT partition has its own entry in the table.", "У каждого раздела GPT есть своя запись в таблице.");
            A("partcode.result.mbr-2tib", "On MBR every partition ends within the first 2 TB.", "На MBR каждый раздел заканчивается в пределах первых 2 ТБ.");
            A("partcode.result.mbr-logicals", "Logical partitions lie inside the extended container.", "Логические разделы лежат внутри расширенного раздела.");
            A("partcode.result.mbr-primaries", "MBR holds at most 4 primary partitions.", "В MBR не больше 4 основных разделов.");
            A("partcode.result.overlap", "No two partitions overlap.", "Разделы не пересекаются.");
            A("partcode.safety.backup", "A Critical plan needs a verified image of the disk on another physical disk first.", "Для плана с критическим риском сначала нужен проверенный образ диска на другом физическом диске.");
            A("partcode.safety.confirm", "A Critical plan needs a confirmation text typed by hand.", "Для плана с критическим риском нужно вручную набрать текст подтверждения.");
            A("partcode.safety.disk-state", "The disk must be online and writable.", "Диск должен быть в сети и доступен для записи.");
            A("partcode.safety.disk-type", "The disk must be a basic disk (not dynamic, not a Storage Spaces member, no LVM, RAID, BitLocker or LUKS container).", "Диск должен быть базовым (не динамическим, не из дисковых пространств, без LVM, RAID, BitLocker и LUKS).");
            A("partcode.safety.duplicate-signature", "No other disk may have the same disk signature (GPT disk GUID or MBR signature).", "Ни у одного другого диска не должно быть такой же подписи (GUID диска GPT или подпись MBR).");
            A("partcode.safety.dry-run", "The plan must simulate without errors on the disk as it is now.", "План должен без ошибок моделироваться на диске в его нынешнем состоянии.");
            A("partcode.safety.feature", "Writing must be enabled in this version for every operation of the plan.", "Запись должна быть включена в этой версии для каждой операции плана.");
            A("partcode.safety.fingerprint", "The partition table must be unchanged since the plan was made.", "Таблица разделов не должна измениться с тех пор, как составлен план.");
            A("partcode.safety.health", "The health of the disk must be known and not bad.", "Состояние диска должно быть известно и не плохое.");
            A("partcode.safety.identity-noserial", "The disk reports no serial number, so it cannot be told apart from an identical disk.", "Диск не сообщает серийный номер, поэтому его нельзя отличить от такого же диска.");
            A("partcode.safety.protected-unknown", "Which volumes of the disk the running Windows needs could not be determined.", "Не удалось определить, какие тома диска нужны работающей Windows.");
            A("partcode.safety.identity", "The disk (serial number, model, size, bus) must be the one the plan was made for.", "Это должен быть тот самый диск, для которого составлен план (серийный номер, модель, размер, шина).");
            A("partcode.safety.job", "No backup, restore or clone may be running.", "Не должно идти копирование, восстановление или клонирование.");
            A("partcode.safety.plan", "There is no plan.", "Плана нет.");
            A("partcode.safety.plan-empty", "The plan must contain at least one operation.", "В плане должна быть хотя бы одна операция.");
            A("partcode.safety.protected", "No operation may touch a volume the running Windows needs (system, boot, page file, this program).", "Операции не должны затрагивать тома, нужные работающей Windows (системный, загрузочный, файл подкачки, эта программа).");
            A("partcode.safety.style", "The partition style must be known and must not be a hybrid MBR or a bare file system.", "Стиль разделов должен быть известен; гибридный MBR и файловая система без таблицы не подходят.");
            A("partcode.safety.table", "The partition table must be consistent.", "Таблица разделов должна быть целой.");
            A("partcode.shrink.not-smaller", "The new size must be smaller than the current one.", "Новый размер должен быть меньше текущего.");
            A("partcode.shrink.too-small", "The partition is too small to shrink.", "Раздел слишком мал, чтобы его уменьшать.");
            A("partcode.size.above-fs-max", "The file system cannot be that large.", "Файловая система не может быть настолько большой.");
            A("partcode.size.below-fs-min", "The new size is below the minimum for the file system.", "Новый размер меньше минимального для этой файловой системы.");
            A("partcode.size.empty", "No size was entered.", "Размер не введён.");
            A("partcode.size.invalid", "The size is not a number.", "Размер не является числом.");
            A("partcode.size.negative", "A size cannot be negative.", "Размер не может быть отрицательным.");
            A("partcode.size.not-sector-multiple", "The size must be a whole number of sectors.", "Размер должен быть целым числом секторов.");
            A("partcode.size.overflow", "The size is too large.", "Размер слишком велик.");
            A("partcode.size.too-small", "The size must be at least 1 MB.", "Размер должен быть не меньше 1 МБ.");
            A("partcode.size.unit", "Unknown unit of size.", "Неизвестная единица размера.");
            A("partcode.stage.not-available", "This operation is not available in this version.", "Эта операция в этой версии недоступна.");
            A("partcode.table.damaged", "The partition table has errors; every change is blocked until they are fixed.", "В таблице разделов есть ошибки; пока они не исправлены, любые изменения заблокированы.");
            A("partcode.target.not-found", "The partition is not in the planned layout.", "Раздела нет в запланированной раскладке.");
            A("partcode.unhide.not-hidden", "The partition is not hidden.", "Раздел не скрыт.");
            A("partcode.volume.boot", "This partition is needed to boot the running Windows.", "Этот раздел нужен для загрузки работающей Windows.");
            A("partcode.volume.pagefile", "This volume holds a page file of the running Windows.", "На этом томе лежит файл подкачки работающей Windows.");
            A("partcode.volume.program", "This program runs from this volume.", "Эта программа запущена с этого тома.");
            A("partcode.volume.protected", "The running Windows needs this volume.", "Этот том нужен работающей Windows.");
            A("partcode.volume.system", "This is the system volume of the running Windows.", "Это системный том работающей Windows.");
            A("partcode.volume.protection-unknown", "Which volumes of this disk the running Windows needs could not be determined; every partition is treated as protected.", "Не удалось определить, какие тома этого диска нужны работающей Windows; все разделы считаются защищёнными.");
            A("partcode.volume.protected-unmatched", "A volume the running Windows needs is on this disk but cannot be matched to a partition; every partition is treated as protected.", "Нужный работающей Windows том находится на этом диске, но его не удалось сопоставить с разделом; все разделы считаются защищёнными.");

            // codes: problems found in the partition table (PartLayout.cs)
            A("partcode.disk.physical-sector", "The physical sector size is not plausible; the logical size is used.", "Размер физического сектора неправдоподобен; используется логический.");
            A("partcode.disk.sector-size", "This logical sector size is not supported.", "Такой логический размер сектора не поддерживается.");
            A("partcode.disk.size", "The disk size is not valid.", "Недопустимый размер диска.");
            A("partcode.disk.size-not-multiple", "The disk size is not a whole number of sectors; the last bytes are ignored.", "Размер диска не кратен сектору; последние байты не учитываются.");
            A("partcode.disk.too-small", "The disk is smaller than one sector.", "Диск меньше одного сектора.");
            A("partcode.fs.probe-limit", "Only the first partitions are examined for a file system.", "Файловая система определяется только у первых разделов.");
            A("partcode.gpt.backup-mismatch", "The primary and the backup GPT differ.", "Основная и резервная копии GPT различаются.");
            A("partcode.gpt.backup-not-at-end", "The backup GPT is not at the end of the disk (the disk may have been enlarged).", "Резервная копия GPT не в конце диска (возможно, диск увеличили).");
            A("partcode.gpt.disk-too-small", "The disk is too small for a GPT.", "Диск слишком мал для GPT.");
            A("partcode.gpt.duplicate-guid", "Two partitions share the same GUID.", "У двух разделов одинаковый GUID.");
            A("partcode.gpt.hybrid-mbr", "Hybrid MBR: the protective MBR also lists partitions. Treat this disk as read-only.", "Гибридный MBR: в защитном MBR есть ещё и разделы. Считайте такой диск доступным только для чтения.");
            A("partcode.gpt.no-protective-mbr", "A GPT is present, but the protective MBR is missing.", "GPT есть, а защитного MBR нет.");
            A("partcode.gpt.no-valid-table", "Neither copy of the GPT is usable; no partitions can be listed.", "Ни одна из копий GPT непригодна; список разделов получить нельзя.");
            A("partcode.gpt.pmbr-size", "The protective MBR entry has an unusual size.", "Запись защитного MBR имеет необычный размер.");
            A("partcode.gpt.pmbr-start", "The protective MBR entry does not start at sector 1.", "Запись защитного MBR начинается не с сектора 1.");
            A("partcode.gpt.revision", "The GPT revision is not 1.0.", "Версия GPT не 1.0.");
            A("partcode.gpt.too-many-entries", "The GPT declares too many entries to be read.", "В GPT заявлено слишком много записей, чтобы их прочитать.");
            A("partcode.gpt.usable-range", "The usable range of the GPT is not valid for this disk.", "Рабочая область GPT не подходит для этого диска.");
            A("partcode.gpt.using-backup", "The primary GPT is damaged; the partitions are read from the backup copy.", "Основная копия GPT повреждена; разделы прочитаны из резервной копии.");
            A("partcode.gpt.zero-part-guid", "A partition has no unique GUID.", "У раздела нет уникального GUID.");
            A("partcode.issues.truncated", "There are too many problems; the rest are not listed.", "Проблем слишком много; остальные не перечислены.");
            A("partcode.mbr.bad-status", "A boot flag byte is neither 0x00 nor 0x80.", "Байт загрузочного флага не равен ни 0x00, ни 0x80.");
            A("partcode.mbr.disk-over-2tib", "The disk is larger than MBR can address; the space beyond 2 TB cannot be used.", "Диск больше, чем может адресовать MBR; место свыше 2 ТБ использовать нельзя.");
            A("partcode.mbr.ebr-bad-link", "A link in the extended partition chain has the wrong type; the chain ends there.", "Звено цепочки расширенных разделов имеет неверный тип; цепочка на нём обрывается.");
            A("partcode.mbr.ebr-bad-signature", "An extended boot record has no 55AA signature.", "У записи EBR нет подписи 55AA.");
            A("partcode.mbr.ebr-empty", "An extended boot record describes no partition.", "Запись EBR не описывает ни одного раздела.");
            A("partcode.mbr.ebr-loop", "The chain of extended boot records loops back.", "Цепочка записей EBR зациклена.");
            A("partcode.mbr.ebr-outside-extended", "An extended boot record lies outside the extended partition.", "Запись EBR лежит за пределами расширенного раздела.");
            A("partcode.mbr.ebr-truncated", "An extended boot record is outside the disk or unreadable.", "Запись EBR вне диска или не читается.");
            A("partcode.mbr.logical-outside-extended", "A logical partition is not inside the extended partition.", "Логический раздел лежит не внутри расширенного.");
            A("partcode.mbr.multiple-active", "More than one partition is marked active.", "Активными отмечены несколько разделов.");
            A("partcode.mbr.multiple-extended", "There is more than one extended partition; only the first is followed.", "Расширенных разделов больше одного; учтён только первый.");
            A("partcode.mbr.nested-extended", "A logical partition has an extended type.", "У логического раздела расширенный тип.");
            A("partcode.mbr.part-beyond-2tib", "A partition ends beyond the MBR limit of 2 TB.", "Раздел заканчивается за пределом MBR в 2 ТБ.");
            A("partcode.mbr.protective-entry", "A GPT protective entry is present in an MBR that is read as MBR.", "В MBR, прочитанном как MBR, есть защитная запись GPT.");
            A("partcode.mbr.stale-gpt", "A GPT header is left over on this MBR disk (from an earlier GPT?). The MBR is used.", "На этом диске MBR остался заголовок GPT (от прежней GPT?). Используется MBR.");
            A("partcode.mbr.too-many-logicals", "The chain of logical partitions is too long; the rest is ignored.", "Цепочка логических разделов слишком длинная; остальное не учтено.");
            A("partcode.parse.internal", "Internal error while reading the partition table.", "Внутренняя ошибка при чтении таблицы разделов.");
            A("partcode.part.beyond-disk", "A partition ends beyond the end of the disk.", "Раздел заканчивается за концом диска.");
            A("partcode.part.inverted", "A partition ends before it starts.", "Раздел заканчивается раньше, чем начинается.");
            A("partcode.part.lba-overflow", "The sector numbers of a partition are too large to be valid.", "Номера секторов раздела слишком велики.");
            A("partcode.part.misaligned", "A partition does not start on a physical sector boundary; writes to it will be slow.", "Раздел начинается не на границе физического сектора; запись в него будет медленной.");
            A("partcode.part.not-1mib-aligned", "A partition does not start on a 1 MB boundary.", "Раздел начинается не на границе 1 МБ.");
            A("partcode.part.outside-usable", "A partition lies outside the usable area of the table.", "Раздел лежит за пределами рабочей области таблицы.");
            A("partcode.part.overlap", "Two partitions overlap.", "Два раздела пересекаются.");
            A("partcode.part.overlaps-table", "A partition overlaps the partition table itself.", "Раздел пересекается с самой таблицей разделов.");
            A("partcode.part.zero-length", "A partition has zero length.", "У раздела нулевая длина.");
            A("partcode.read.failed", "Some sectors could not be read; the layout may be incomplete.", "Часть секторов прочитать не удалось; раскладка может быть неполной.");
            A("partcode.read.mbr", "The first sector of the disk could not be read.", "Первый сектор диска не читается.");
            A("partcode.read.no-reader", "There is no way to read the disk.", "Нет способа прочитать диск.");
            A("partcode.read.open-failed", "The disk could not be opened for reading.", "Не удалось открыть диск для чтения.");
            foreach (string who in new string[] { "primary", "backup" })
            {
                string en = who, ru = who == "primary" ? "основной" : "резервной";
                A("partcode.gpt." + who + "-missing", "The " + en + " GPT header is missing or unreadable.", "Заголовок " + ru + " копии GPT отсутствует или не читается.");
                A("partcode.gpt." + who + "-header-size", "The " + en + " GPT header has an invalid size.", "У заголовка " + ru + " копии GPT недопустимый размер.");
                A("partcode.gpt." + who + "-header-crc", "The checksum (CRC) of the " + en + " GPT header is wrong.", "Контрольная сумма (CRC) заголовка " + ru + " копии GPT неверна.");
                A("partcode.gpt." + who + "-header-lba", "The " + en + " GPT header says it is at a different place.", "Заголовок " + ru + " копии GPT указывает другое своё расположение.");
                A("partcode.gpt." + who + "-entry-size", "The entry size in the " + en + " GPT is not valid.", "Недопустимый размер записи в " + ru + " копии GPT.");
                A("partcode.gpt." + who + "-entries-truncated", "The partition entries of the " + en + " GPT do not fit on the disk or cannot be read.", "Записи разделов " + ru + " копии GPT не помещаются на диск или не читаются.");
                A("partcode.gpt." + who + "-entries-location", "The partition entries of the " + en + " GPT overlap the usable area or the header.", "Записи разделов " + ru + " копии GPT пересекаются с рабочей областью или заголовком.");
                A("partcode.gpt." + who + "-entries-crc", "The checksum (CRC) of the partition entries of the " + en + " GPT is wrong.", "Контрольная сумма (CRC) записей разделов " + ru + " копии GPT неверна.");
            }
        }

        // ---------------------------------------------------------------- Boot stick system image: download and check (T-U13)

        static void AddUsbFetchStrings()
        {
            A("usb.fetch.err.pin", "The description of the boot system does not match this version of the program, so it was not used.",
                                   "Описание системы загрузки не соответствует этой версии программы, поэтому оно не использовано.");
            A("usb.fetch.err.manifest", "The description of the boot system cannot be used: {0}", "Описание системы загрузки нельзя использовать: {0}");
            A("usb.fetch.bad.json", "it is not a valid description file", "это не корректный файл описания");
            A("usb.fetch.bad.format", "its format is not supported", "его формат не поддерживается");
            A("usb.fetch.bad.base", "it belongs to a different system release", "оно относится к другому выпуску системы");
            A("usb.fetch.bad.roles", "the list of files is incomplete or wrong", "список файлов неполный или неверный");
            A("usb.fetch.bad.name", "a file name is not allowed", "недопустимое имя файла");
            A("usb.fetch.bad.size", "a file size is out of the allowed range", "размер файла вне допустимых пределов");
            A("usb.fetch.bad.hash", "a checksum is missing or malformed", "контрольная сумма отсутствует или записана неверно");
            A("usb.fetch.bad.minapp", "the required program version is missing or malformed", "не указана или неверно записана требуемая версия программы");
            A("usb.fetch.err.minapp", "This boot system needs Disk Duplicator {0} or newer. Update the program first.",
                                      "Для этой системы загрузки нужна программа Disk Duplicator версии {0} или новее. Сначала обновите программу.");
            A("usb.fetch.err.space", "Not enough free space for the download: {0} needed, {1} free. Choose another folder or free some space.",
                                     "Недостаточно свободного места для загрузки: нужно {0}, свободно {1}. Выберите другую папку или освободите место.");
            A("usb.fetch.err.verify", "The downloaded file {0} is damaged: its size or checksum does not match. It was deleted.",
                                      "Загруженный файл {0} повреждён: размер или контрольная сумма не совпадают. Файл удалён.");
            A("usb.fetch.err.net", "Could not download {0}: {1}", "Не удалось загрузить {0}: {1}");
            A("usb.fetch.err.early", "The connection ended before the whole file was received.", "Соединение закрылось, не передав файл целиком.");
            A("usb.fetch.err.url", "The download address is not allowed.", "Адрес загрузки недопустим.");
            A("usb.fetch.err.offline.missing", "The file {0} was not found in the chosen folder or files.", "Файл {0} не найден в выбранной папке или среди выбранных файлов.");
            A("usb.fetch.err.offline.verify", "The file {0} does not match the expected size or checksum. Download it again.",
                                              "Файл {0} не совпадает с ожидаемым размером или контрольной суммой. Загрузите его заново.");
            A("usb.fetch.err.raw", "The system image is damaged: the unpacked data does not match its size or checksum.",
                                   "Образ системы повреждён: распакованные данные не совпадают с ожидаемым размером или контрольной суммой.");
            A("usb.fetch.err.unsafe", "A folder outside the program's temporary folder will not be deleted: {0}",
                                      "Папка вне временной папки программы не будет удалена: {0}");
            A("usb.fetch.log.get", "Downloading {0} ({1})", "Загрузка {0} ({1})");
            A("usb.fetch.log.resume", "Continuing {0} from {1}", "Продолжение загрузки {0} с {1}");
            A("usb.fetch.log.retry", "Connection problem with {0}. Trying again in {1} s. ({2})",
                                     "Нет связи при загрузке {0}. Повтор через {1} с. ({2})");
            A("usb.fetch.log.wait", "Waiting for the network: the download is retried for {0} min. Stop cancels at once.",
                                    "Ожидание сети: загрузка повторяется в течение {0} мин. «Стоп» отменяет сразу.");
            A("usb.fetch.log.again", "{0} does not match its checksum after being continued. It was discarded and is downloaded once more.",
                                     "{0} после докачки не совпал с контрольной суммой. Он отброшен и загружается ещё раз.");
            A("usb.fetch.log.unusable", "The earlier copy of {0} cannot be used safely and is not continued",
                                        "Ранее загруженную часть {0} нельзя использовать безопасно, она не продолжается");
            A("usb.fetch.err.disk", "Could not save {0}: {1}", "Не удалось сохранить {0}: {1}");
            A("usb.fetch.log.ok", "{0} downloaded and verified", "{0} загружен и проверен");
            A("usb.fetch.log.check", "Checking {0}", "Проверка {0}");
            A("usb.fetch.log.stale", "Removed a leftover temporary folder {0}", "Удалена оставшаяся временная папка {0}");
            A("usb.fetch.log.left", "The temporary folder {0} was not removed completely: {1}", "Временная папка {0} удалена не полностью: {1}");
            A("usb.fetch.left.notempty", "{0} is a subfolder with content, which the program does not create, so it was not entered",
                                         "{0} — вложенная папка с содержимым; программа таких не создаёт, поэтому в неё не заходила");
            A("usb.fetch.left.moved", "{0} does not lie in the folder itself, so it was not deleted", "{0} находится не в самой папке, поэтому не удалён");
            A("usb.fetch.log.foreign", "The leftover temporary folder {0} belongs to another account, so it was not removed",
                                       "Оставшаяся временная папка {0} принадлежит другой учётной записи, поэтому не удалена");
        }

        // ---------------------------------------------------------------- Bootable USB drive: choice of the drive, layout (T-U12)

        static void AddUsbPlanStrings()
        {
            // why a disk cannot become a bootable drive
            A("usb.plan.notusb", "Disk {0} is not a USB drive (bus: {1}). A bootable drive can only be written to a USB flash drive or another USB drive.",
                                 "Диск {0} подключён не по USB (шина: {1}). Загрузочную флешку можно записать только на USB-накопитель.");
            A("usb.plan.busunknown", "unknown", "неизвестна");
            A("usb.plan.protunknown", "Some system queries failed, so it is not known whether the running Windows needs disk {0}. Nothing will be written to it. Refresh the list of disks and try again.",
                                      "Часть системных запросов не удалась, поэтому неизвестно, нужен ли диск {0} работающей Windows. Запись на него не выполняется. Обновите список дисков и попробуйте ещё раз.");
            A("usb.plan.tempunknown", "The disk that holds the temporary folder could not be determined, so no drive can be chosen safely. Choose another temporary folder.",
                                      "Не удалось определить, на каком диске находится временная папка, поэтому безопасно выбрать накопитель нельзя. Выберите другую временную папку.");
            A("usb.plan.temptarget", "Disk {0} holds the temporary folder for the download. Choose another temporary folder or another drive.",
                                     "На диске {0} находится временная папка для скачивания. Выберите другую временную папку или другой накопитель.");
            A("usb.plan.imageunknown", "The disk that holds the image file {0} could not be determined. Copy the file to a local disk and choose it again.",
                                       "Не удалось определить, на каком диске находится файл образа {0}. Скопируйте файл на локальный диск и выберите его снова.");
            A("usb.plan.imagetarget", "Disk {0} holds the image file you chose ({1}). Copy the file to another disk first.",
                                      "На диске {0} находится выбранный файл образа ({1}). Сначала скопируйте файл на другой диск.");
            A("usb.plan.sector", "Disk {0} uses {1}-byte sectors. A bootable drive needs 512-byte sectors.",
                                 "У диска {0} секторы по {1} байт, а для загрузочной флешки нужны секторы по 512 байт.");
            A("usb.plan.toosmall", "Disk {0} is too small ({1}). A bootable drive needs a drive sold as 8 GB or larger.",
                                   "Диск {0} слишком мал ({1}). Нужна флешка объёмом от 8 ГБ.");
            A("usb.plan.mbrlimit", "Disk {0} is too large ({1}): the MBR partition table of a bootable drive can address at most 2 TB.",
                                   "Диск {0} слишком велик ({1}): таблица разделов MBR загрузочной флешки охватывает не более 2 ТБ.");
            // the extra confirmation for a large disk
            A("usb.plan.large", "Disk {0} is {1}, which is large for a flash drive: it may be an external disk with your data. Everything on it will be erased. Make sure this is the right drive.",
                                "Объём диска {0} — {1}. Для флешки это много: возможно, это внешний диск с вашими данными. Всё его содержимое будет стёрто. Убедитесь, что выбран нужный накопитель.");
            // a volume on the drive, listed in the confirmation
            A("usb.plan.volume", "{0} — {1}, {2}", "{0} — {1}, {2}");
            A("usb.plan.vol.noletter", "(no drive letter)", "(без буквы диска)");
            A("usb.plan.vol.label", "\"{0}\"", "«{0}»");
            A("usb.plan.vol.nofs", "unknown file system", "файловая система не распознана");
            // the system files and the layout
            A("usb.plan.head.size", "The boot code file (head.bin) is {0} bytes long instead of {1}.",
                                    "Размер файла загрузчика (head.bin) — {0} байт вместо {1}.");
            A("usb.plan.head.bootcode", "The boot code file (head.bin) does not contain the expected GRUB boot code.",
                                        "Файл загрузчика (head.bin) не содержит ожидаемого кода загрузки GRUB.");
            A("usb.plan.head.core", "The boot code file (head.bin) does not contain a valid GRUB core image.",
                                    "В файле загрузчика (head.bin) нет корректного основного образа GRUB (core.img).");
            A("usb.plan.sigzero", "The disk signature must not be zero.", "Подпись диска не может быть нулевой.");
            A("usb.plan.badsize", "A disk of {0} sectors cannot hold the layout of a bootable drive.",
                                  "На диск из {0} секторов разметку загрузочной флешки записать нельзя.");
            // why a drive is not a bootable drive made by this program (no update of the system)
            A("usb.plan.notours.short", "The first sector of the drive could not be read in full.", "Первый сектор накопителя прочитан не полностью.");
            A("usb.plan.notours.nombr", "The drive has no MBR partition table.", "На накопителе нет таблицы разделов MBR.");
            A("usb.plan.notours.gpt", "The drive has a GPT partition table; a bootable drive made by this program uses MBR.",
                                      "На накопителе таблица разделов GPT, а загрузочная флешка этой программы использует MBR.");
            A("usb.plan.notours.p1", "Partition 1 is not the 2 GB system partition of a bootable drive made by this program.",
                                     "Раздел 1 не является системным разделом (2 ГБ) загрузочной флешки этой программы.");
            A("usb.plan.notours.p2", "Partition 2 is not the data partition of a bootable drive made by this program.",
                                     "Раздел 2 не является разделом данных загрузочной флешки этой программы.");
            A("usb.plan.notours.beyond", "The partition table describes a larger drive than this one.",
                                         "Таблица разделов описывает накопитель большего объёма, чем этот.");
        }

        // ---------------------------------------------------------------- Bootable USB drive: writing and the one-button job (T-U14)

        static void AddUsbWriteStrings()
        {
            // the nine steps of the job (docs/BOOT_USB.md section 4)
            A("usb.job.step.1", "Checking the drive", "Проверка флешки");
            A("usb.job.step.2", "Downloading the system", "Скачивание системы");
            A("usb.job.step.3", "Checking the system image", "Проверка образа системы");
            A("usb.job.step.4", "Preparing the drive", "Подготовка флешки");
            A("usb.job.step.5", "Writing the system", "Запись системы");
            A("usb.job.step.6", "Checking what was written", "Проверка записи");
            A("usb.job.step.7", "Adding the program", "Добавление программы");
            A("usb.job.step.8", "Cleaning up", "Очистка");
            A("usb.job.step.9", "Done", "Готово");
            // the job log
            A("usb.job.log.start.create", "Creating a bootable drive on disk {0} ({1}).", "Создание загрузочной флешки на диске {0} ({1}).");
            A("usb.job.log.start.system", "Updating the system on the bootable drive, disk {0} ({1}). Your files on the drive are kept.",
                                          "Обновление системы на загрузочной флешке, диск {0} ({1}). Ваши файлы на флешке сохраняются.");
            A("usb.job.log.start.program", "Updating the program on the bootable drive, disk {0} ({1}).", "Обновление программы на загрузочной флешке, диск {0} ({1}).");
            A("usb.job.log.offline", "Using the system files you chose: {0}", "Используются выбранные вами файлы системы: {0}");
            A("usb.job.log.copied", "{0} copied to the drive and checked", "{0} скопирован на флешку и проверен");
            A("usb.job.log.temp", "Temporary files removed", "Временные файлы удалены");
            A("usb.job.log.kept", "The downloaded data is kept for the next attempt", "Загруженные данные сохранены для следующей попытки");
            A("usb.job.log.done.create", "The bootable drive is ready.", "Загрузочная флешка готова.");
            A("usb.job.log.done.update", "The bootable drive is updated.", "Загрузочная флешка обновлена.");
            A("usb.job.log.cancelled", "Cancelled.", "Отменено.");
            A("usb.job.log.failed", "Stopped because of an error: {0}", "Остановлено из-за ошибки: {0}");
            A("usb.job.hint", "To start a computer from this drive, plug it in, switch the computer on and open its boot menu (usually F12, F11, F8 or Esc), then choose the USB drive.",
                              "Чтобы загрузить компьютер с этой флешки, вставьте её, включите компьютер, откройте меню загрузки (обычно F12, F11, F8 или Esc) и выберите USB-накопитель.");
            // job errors
            A("usb.job.err.notours", "Disk {0} is not a bootable drive made by this program, so it cannot be updated: {1}",
                                     "Диск {0} не является загрузочной флешкой этой программы, поэтому обновить его нельзя: {1}");
            A("usb.job.err.eligibility", "Nothing will be written to disk {0}: {1}", "Запись на диск {0} не выполняется: {1}");
            A("usb.job.err.unfinished", "Creating or updating the system on this drive did not finish, so only the program cannot be updated. Choose Finish in the list of drives.",
                                        "Создание или обновление системы на этой флешке не завершено, поэтому обновить только программу нельзя. Выберите «Завершить» в списке флешек.");
            A("usb.job.err.unchecked", "The data partition of the drive could not be checked, so only the program cannot be updated. Choose Finish in the list of drives.",
                                       "Не удалось проверить раздел данных флешки, поэтому обновить только программу нельзя. Выберите «Завершить» в списке флешек.");
            // what the drive holds (after an interruption, and for the choice screen)
            A("usb.write.state.unchanged", "Nothing on the drive was changed.", "На флешке ничего не изменено.");
            A("usb.write.state.unknown", "The first sector of the drive could not be read.", "Не удалось прочитать первый сектор флешки.");
            A("usb.write.state.blank", "The drive has no partition table now, so Windows shows it as an empty disk. Part of its earlier contents is overwritten. Create the bootable drive again, or format the drive in Windows to use it as before.",
                                       "Сейчас на флешке нет таблицы разделов, поэтому Windows показывает её как пустой диск. Часть прежнего содержимого перезаписана. Создайте загрузочную флешку заново или отформатируйте флешку в Windows, чтобы пользоваться ею как раньше.");
            A("usb.write.state.foreign", "The drive holds other partitions or data. Creating a bootable drive erases everything on it.",
                                         "На флешке другие разделы или данные. При создании загрузочной флешки всё её содержимое будет стёрто.");
            A("usb.write.state.ours", "This is a bootable drive made by Disk Duplicator.", "Это загрузочная флешка, созданная Disk Duplicator.");
            A("usb.write.state.nodata", "The system was written, but the data partition was not prepared. Create the bootable drive again.",
                                        "Система записана, но раздел для данных не подготовлен. Создайте загрузочную флешку заново.");
            A("usb.write.state.incomplete", "Creating this bootable drive did not finish: the program or the final check is missing. Choose Finish in the list of drives to complete it.",
                                            "Создание этой загрузочной флешки не завершено: не хватает программы или итоговой проверки. Выберите «Завершить» в списке флешек, чтобы закончить.");
            A("usb.write.state.updateinterrupted", "The update of the system on this drive did not finish. Your files on the drive are intact, but the drive may not start a computer (computers in BIOS mode certainly will not start from it) until it is finished. Choose Finish in the list of drives to complete it.",
                                                   "Обновление системы на этой флешке не завершено. Ваши файлы на флешке целы, но компьютер с неё может не загрузиться (компьютеры в режиме BIOS точно не загрузятся) — пока обновление не завершено. Выберите «Завершить» в списке флешек, чтобы закончить.");
            A("usb.write.state.unchecked", "This is a bootable drive made by Disk Duplicator, but its data partition could not be checked, so it may be unfinished. Choose Finish in the list of drives to make sure it is complete.",
                                           "Это загрузочная флешка Disk Duplicator, но её раздел данных проверить не удалось, поэтому она может быть не завершена. Выберите «Завершить» в списке флешек, чтобы убедиться, что она готова.");
            A("usb.write.state.programincomplete", "Updating the program on this drive did not finish: the program files on it may not match each other. The system on the drive is intact. Update the program again.",
                                                   "Обновление программы на этой флешке не завершено: файлы программы на ней могут не соответствовать друг другу. Система на флешке цела. Обновите программу ещё раз.");
            // writer errors
            A("usb.write.err.sector", "{0} uses {1}-byte sectors; a bootable drive needs 512-byte sectors.", "У накопителя {0} секторы по {1} байт, а для загрузочной флешки нужны секторы по 512 байт.");
            A("usb.write.err.size", "The size of the drive changed since it was checked. Nothing was written.", "Объём флешки изменился после проверки. Ничего не записано.");
            A("usb.write.err.notours", "The drive is no longer a bootable drive made by this program ({0}). Nothing more is written.",
                                       "Флешка больше не является загрузочной флешкой этой программы ({0}). Запись прекращена.");
            A("usb.write.err.tablediff", "its partition table differs from the one checked before", "её таблица разделов отличается от проверенной ранее");
            A("usb.write.err.changed", "The first sector of the drive changed during the update, so the update was stopped.",
                                       "Первый сектор флешки изменился во время обновления, поэтому обновление остановлено.");
            A("usb.write.err.head", "The boot code file (head.bin) does not match the system description: it may have changed after it was checked. Nothing was written.",
                                    "Файл загрузчика (head.bin) не соответствует описанию системы: возможно, он изменился после проверки. Ничего не записано.");
            A("usb.write.err.rawsize", "The system image has the wrong size: {0} bytes instead of {1}.", "Образ системы неверного размера: {0} байт вместо {1}.");
            A("usb.write.err.p1short", "The system image ended too early.", "Образ системы закончился раньше времени.");
            A("usb.write.err.verify", "The check after writing failed: the system on the drive differs from the image. The drive may be faulty; try another one.",
                                      "Проверка после записи не прошла: система на флешке отличается от образа. Возможно, флешка неисправна; попробуйте другую.");
            A("usb.write.err.p1lock", "The system partition of the drive is in use and could not be locked, so Windows could change it during the update. Nothing was written. Close the windows and programs that use the drive and try again.",
                                      "Системный раздел флешки используется и не блокируется, поэтому Windows могла бы изменить его во время обновления. Ничего не записано. Закройте окна и программы, которые используют флешку, и повторите.");
            A("usb.write.err.readback", "The first sector read back from the drive differs from what was written. The drive may be faulty.",
                                        "Первый сектор, прочитанный с флешки, отличается от записанного. Возможно, флешка неисправна.");
            A("usb.write.err.invariant", "Internal error: the write plan breaks a safety rule ({0}). Nothing more is written.",
                                         "Внутренняя ошибка: план записи нарушает правило безопасности ({0}). Запись прекращена.");
            A("usb.write.err.beyond", "The step {0} would write beyond the end of the drive. Nothing more is written.",
                                      "Шаг {0} записал бы данные за концом флешки. Запись прекращена.");
            A("usb.write.err.nop2", "Windows does not show the data partition of the drive (this needs Windows 10 version 1703 or newer).",
                                    "Windows не показывает раздел данных флешки (для этого нужна Windows 10 версии 1703 или новее).");
            A("usb.write.err.volmismatch", "The volume Windows shows for the data partition does not match its place on the drive, so it was not touched.",
                                           "Том, который Windows показывает для раздела данных, не совпадает с его положением на флешке, поэтому он не изменён.");
            A("usb.write.err.format", "Windows could not format the data partition (result {0}).", "Windows не смогла отформатировать раздел данных (результат {0}).");
            A("usb.write.err.p2fs", "The data partition of the drive is not exFAT ({0}), so it is not the one this program made. Nothing was changed. Create the bootable drive again.",
                                    "Раздел данных флешки не exFAT ({0}), значит, его создала не эта программа. Ничего не изменено. Создайте загрузочную флешку заново.");
            A("usb.write.err.reparse", "{0} on the drive is a link (a reparse point), so it was not used.", "{0} на флешке является ссылкой (точкой повторной обработки), поэтому не использован.");
            A("usb.write.err.program", "The program file changed after the program started, so it was not copied to the drive. Start the program again.",
                                       "Файл программы изменился после её запуска, поэтому он не скопирован на флешку. Запустите программу заново.");
            A("usb.write.err.copy", "Could not write {0} to the drive: {1}", "Не удалось записать {0} на флешку: {1}");
            A("usb.fs.err", "{0} failed for {1}: {2} (Windows error {3})", "Операция {0} для {1} не выполнена: {2} (ошибка Windows {3})");
            A("usb.write.err.copyverify", "{0} read back from the drive differs from what was written. The drive may be faulty.",
                                          "{0}, прочитанный с флешки, отличается от записанного. Возможно, флешка неисправна.");
            // writer log
            A("usb.write.log.lock", "Volumes on the drive locked and dismounted: {0}", "Тома на флешке заблокированы и отключены: {0}");
            A("usb.write.log.lockfailed", "Volume {0} is in use. It is dismounted anyway: programs with files open there lose them.",
                                          "Том {0} используется. Он всё равно отключается: программы, открывшие на нём файлы, потеряют к ним доступ.");
            A("usb.write.log.zero", "The old partition table is erased", "Старая таблица разделов стёрта");
            A("usb.write.log.p1", "Writing the system partition ({0})", "Запись системного раздела ({0})");
            A("usb.write.log.gap", "Writing the BIOS boot loader", "Запись загрузчика BIOS");
            A("usb.write.log.bootcode", "Updating the boot code in the first sector; the partition table is kept", "Обновление кода загрузки в первом секторе; таблица разделов сохраняется");
            A("usb.write.log.table", "Writing the boot code and the new partition table", "Запись кода загрузки и новой таблицы разделов");
            A("usb.write.log.props", "Windows reads the partition table of the drive again", "Windows заново читает таблицу разделов флешки");
            A("usb.write.log.hold", "The system partition is kept locked until the end", "Системный раздел остаётся заблокированным до конца");
            A("usb.write.log.holdfail", "The system partition could not be locked; Windows may write its usual service files there (it has already been checked)", "Не удалось заблокировать системный раздел; Windows может записать туда свои обычные служебные файлы (раздел уже проверен)");
            A("usb.write.log.format", "Formatting the data partition (exFAT, DDDATA)", "Форматирование раздела данных (exFAT, DDDATA)");
            A("usb.write.log.formatted", "The data partition is formatted", "Раздел данных отформатирован");
            A("usb.write.log.verify", "Reading the system partition back ({0})", "Чтение системного раздела для проверки ({0})");
            A("usb.write.log.verified", "The system on the drive matches the image", "Система на флешке совпадает с образом");
            // DiskDuplicator\drivers\README.txt on the drive: always in both languages, so the same text in both columns
            const string readme =
                "Drivers for the Disk Duplicator boot system\n" +
                "\n" +
                "Put firmware files (.bin, .fw, .ucode and the like) into the folder \"firmware\", and Debian packages (.deb) into this folder.\n" +
                "They are installed automatically when a computer starts from this drive.\n" +
                "Windows drivers (.inf, .sys) do not work in this system. Kernel modules (.ko) that are not signed load only when Secure Boot is turned off.\n" +
                "\n" +
                "Драйверы для системы загрузки Disk Duplicator\n" +
                "\n" +
                "Файлы прошивок (.bin, .fw, .ucode и подобные) положите в папку «firmware», а пакеты Debian (.deb) — в эту папку.\n" +
                "Они устанавливаются автоматически при загрузке компьютера с этой флешки.\n" +
                "Драйверы Windows (.inf, .sys) в этой системе не работают. Неподписанные модули ядра (.ko) загружаются только при выключенном Secure Boot.\n";
            A("usb.write.readme", readme, readme);
        }

        // ---------------------------------------------------------------- Bootable USB drive: the page (T-U15)

        static void AddUsbUiStrings()
        {
            A("usb.ui.nav", "Bootable USB", "Загрузочная флешка");
            A("usb.ui.title", "Bootable USB drive", "Загрузочная флешка");
            A("usb.ui.sub", "Make a USB drive that starts any computer into a ready system with a copy of Disk Duplicator on it, where you can open your files and copy them to another disk even when Windows will not start. One button does it all: the program downloads the system, writes it and adds itself.",
                            "Создайте флешку, с которой запускается любой компьютер: на ней готовая система и копия Disk Duplicator, а свои файлы можно открыть и скопировать на другой диск, даже если Windows не запускается. Всё делает одна кнопка: программа скачивает систему, записывает её и добавляет себя.");
            A("usb.ui.loading", "Reading the disks…", "Чтение дисков…");
            A("usb.ui.nousb", "No suitable USB drive found. Plug in a USB drive of 8 GB or more; everything on it will be erased.",
                              "Подходящей USB-флешки не найдено. Вставьте флешку от 8 ГБ: всё на ней будет стёрто.");
            A("usb.ui.group.other", "Not suitable", "Не подходят");
            A("usb.ui.empty", "An empty drive.", "Пустая флешка.");
            A("usb.ui.info.base", "System {0}", "Система {0}");
            A("usb.ui.info.app", "program {0}", "программа {0}");
            A("usb.ui.info.created", "created {0}", "создана {0}");
            A("usb.ui.btn.create", "Create", "Создать");
            A("usb.ui.refresh", "Refresh list", "Обновить список");
            A("usb.ui.btn.update", "Update", "Обновить");
            A("usb.ui.btn.close", "Close", "Свернуть");
            A("usb.ui.btn.finish", "Finish", "Завершить");
            A("usb.ui.btn.list", "Back to the list", "К списку флешек");
            A("usb.ui.btn.done", "Done", "Готово");
            A("usb.ui.btn.otherfolder", "Choose another folder…", "Выбрать другую папку…");
            A("usb.ui.upd.program", "Update the program", "Обновить программу");
            A("usb.ui.upd.program.hint", "Puts this version of the program on the drive. Takes a few seconds, nothing is downloaded, your files stay.",
                                         "Кладёт на флешку эту версию программы. Занимает несколько секунд, ничего не скачивается, ваши файлы остаются.");
            A("usb.ui.upd.system", "Update the system", "Обновить систему");
            A("usb.ui.upd.system.hint", "Downloads the newest system and writes it to the drive again. Takes several minutes, your files stay.",
                                        "Скачивает свежую систему и записывает её на флешку заново. Занимает несколько минут, ваши файлы остаются.");
            A("usb.ui.offline.link", "I already have the downloaded image…", "У меня уже есть скачанный образ…");
            A("usb.ui.offline.pick", "Choose the folder with the system image (usb-manifest.json, head.bin, p1.img.gz)",
                                     "Выберите папку с образом системы (usb-manifest.json, head.bin, p1.img.gz)");
            A("usb.ui.offline.chosen", "Image from the folder: {0}", "Образ из папки: {0}");
            A("usb.ui.offline.clear", "Download it instead", "Скачивать из интернета");
            A("usb.ui.folder.space", "Choose a folder on a disk with more free space", "Выберите папку на диске с большим свободным местом");
            A("usb.ui.note.changed", "The disks changed, so the question was closed. Choose the drive again.", "Список дисков изменился, поэтому вопрос закрыт. Выберите флешку снова.");

            // the confirmations
            A("usb.ui.dlg.create.title", "Create a bootable drive on disk {0}?", "Создать загрузочную флешку на диске {0}?");
            A("usb.ui.dlg.create.body", "{0}\n{1}\n\nEverything on this drive will be erased and replaced with the boot system. This cannot be undone.",
                                        "{0}\n{1}\n\nВсё содержимое этой флешки будет стёрто и заменено системой для загрузки. Это нельзя отменить.");
            A("usb.ui.dlg.create.vols", "These volumes will be erased:", "Будут стёрты тома:");
            A("usb.ui.dlg.create.check", "I understand that everything on this drive will be erased", "Я понимаю, что всё на этой флешке будет стёрто");
            A("usb.ui.dlg.create.check2", "Yes, I mean to erase this large disk", "Да, я хочу стереть именно этот большой диск");
            A("usb.ui.dlg.create.ok", "Erase and create", "Стереть и создать");
            A("usb.ui.dlg.system.title", "Update the system on disk {0}?", "Обновить систему на диске {0}?");
            A("usb.ui.dlg.finish.title", "Finish the bootable drive on disk {0}?", "Завершить создание флешки на диске {0}?");
            A("usb.ui.dlg.system.body", "{0}\n{1}\n\nThe system on the drive is replaced with the newest one: it is downloaded and written again. Your files on the DDDATA partition stay untouched. Keep the drive plugged in until it is done.",
                                        "{0}\n{1}\n\nСистема на флешке заменяется свежей: она скачивается и записывается заново. Ваши файлы на разделе DDDATA остаются нетронутыми. Не вынимайте флешку, пока всё не закончится.");
            A("usb.ui.dlg.finish.body", "{0}\n{1}\n\nThe system on the drive is written again and the program is added, which completes the drive. Your files on the DDDATA partition stay untouched. Keep the drive plugged in until it is done.",
                                        "{0}\n{1}\n\nСистема на флешке записывается заново и добавляется программа: так флешка будет завершена. Ваши файлы на разделе DDDATA остаются нетронутыми. Не вынимайте флешку, пока всё не закончится.");
            A("usb.ui.dlg.system.stay", "Your files on the DDDATA partition stay untouched. Keep the drive plugged in until it is done.",
                                        "Ваши файлы на разделе DDDATA остаются нетронутыми. Не вынимайте флешку, пока всё не закончится.");
            A("usb.ui.dlg.system.ok", "Update the system", "Обновить систему");
            A("usb.ui.dlg.stop.title", "Stop writing the drive?", "Остановить запись флешки?");
            A("usb.ui.dlg.stop.early", "Nothing has been written to the drive yet. What has been downloaded is kept for the next attempt.", "На флешку пока ничего не записано. Уже загруженное сохранится для следующей попытки.");
            A("usb.ui.dlg.stop.late", "The drive is being written. If you stop now, it will not start a computer until you create it again (an update keeps your files). What has been downloaded is kept for the next attempt.",
                                      "Флешка записывается. Если остановить сейчас, с неё не загрузится компьютер, пока вы не создадите её заново (при обновлении ваши файлы остаются). Уже загруженное сохранится для следующей попытки.");
            A("usb.ui.dlg.stop.ok", "Stop", "Остановить");
            A("usb.ui.dlg.stop.keep", "Keep going", "Продолжить");

            // the run screen
            A("usb.ui.run.create", "Creating the bootable drive", "Создание загрузочной флешки");
            A("usb.ui.run.system", "Updating the system on the drive", "Обновление системы на флешке");
            A("usb.ui.run.program", "Updating the program on the drive", "Обновление программы на флешке");
            A("usb.ui.status", "Step {0} of 9: {1}", "Шаг {0} из 9: {1}");
            A("usb.ui.stopping", "Stopping…", "Останавливаю…");
            A("usb.ui.skipped", "skipped", "пропущено");
            A("usb.ui.stepof", "This step: {0}%", "Этот шаг: {0}%");
            A("usb.ui.speed", "{0}/s", "{0}/с");
            A("usb.ui.left", "{0} left", "осталось {0}");
            A("usb.ui.node.web", "Internet", "Интернет");
            A("usb.ui.node.folder", "Your folder", "Ваша папка");
            A("usb.ui.node.pc", "This computer", "Этот компьютер");
            A("usb.ui.node.stick", "Drive (disk {0})", "Флешка (диск {0})");

            // the results
            A("usb.ui.done.title", "Ready", "Готово");
            A("usb.ui.done.create", "The bootable drive is ready. It took {0}.", "Загрузочная флешка готова. Это заняло {0}.");
            A("usb.ui.done.update", "The bootable drive is updated. It took {0}.", "Загрузочная флешка обновлена. Это заняло {0}.");
            A("usb.ui.done.boot.title", "How to start a computer from this drive", "Как загрузить компьютер с этой флешки");
            A("usb.ui.done.boot", "Plug the drive in, switch the computer on and open its boot menu at once: usually F12 (Dell, Lenovo, Acer, Gigabyte), F11 (MSI, ASRock), F8 or Esc (ASUS), Esc then F9 (HP). Choose the USB drive in the menu.",
                                  "Вставьте флешку, включите компьютер и сразу откройте меню загрузки: обычно F12 (Dell, Lenovo, Acer, Gigabyte), F11 (MSI, ASRock), F8 или Esc (ASUS), Esc, затем F9 (HP). Выберите в меню USB-накопитель.");
            A("usb.ui.done.secure", "If the computer refuses to start from the drive, open its UEFI settings and either enable \"Microsoft 3rd-party UEFI CA\" (a Secure Boot key) or turn Secure Boot off.",
                                    "Если компьютер не загружается с флешки, откройте настройки UEFI и включите «Microsoft 3rd-party UEFI CA» (ключ Secure Boot) либо выключите Secure Boot.");
            A("usb.ui.done.temp", "Temporary files were removed.", "Временные файлы удалены.");
            A("usb.ui.done.kept", "The downloaded data is kept: the next attempt continues from it. It is removed after a successful run or after 7 days.",
                                  "Загруженные данные сохранены: следующая попытка продолжит с того же места. Они удаляются после успешной работы или через 7 дней.");
            A("usb.ui.netwait", "No connection. Waiting for the network and trying again…", "Нет связи. Ожидание сети, загрузка повторяется…");
            A("usb.ui.netwait.short", "Waiting for the network", "Ожидание сети");
            A("usb.ui.done.offline", "Your image files were not touched.", "Ваши файлы образа не тронуты.");
            A("usb.ui.failed.title", "Stopped because of an error", "Остановлено из-за ошибки");
            A("usb.ui.cancelled.title", "Cancelled", "Отменено");
            A("usb.ui.left.title", "What the drive holds now", "Что сейчас на флешке");
            A("usb.ui.again", "You can try again from the list of drives.", "Можно попробовать снова из списка флешек.");
            A("usb.ui.space.hint", "Choose a folder on a disk with more free space: the download goes there, and the job starts again.",
                                   "Выберите папку на диске с большим свободным местом: скачивание пойдёт туда, и работа начнётся заново.");
        }

        public static string T(string key)
        {
            string[] v;
            return d.TryGetValue(key, out v) ? v[Ru ? 1 : 0] : key;
        }

        /// <summary>Every language's text for the key (for the report scrubber, which must recognise log lines in either language).</summary>
        public static string[] All(string key)
        {
            string[] v;
            return d.TryGetValue(key, out v) ? (string[])v.Clone() : new string[0];
        }

        public static string F(string key, params object[] args)
        {
            return string.Format(T(key), args);
        }
    }
}
