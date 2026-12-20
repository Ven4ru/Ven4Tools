# Ven4Tools 8.0

**Установка программ и обслуживание компьютера на Windows и Linux.** На новом ПК выберите готовый набор или соберите свой. Перед установкой проверьте список программ, объём загрузки и диск назначения. Регистрация не нужна.

[Скачать с сайта](https://ven4tools.ru/release-8.html) · [Что изменилось](CHANGELOG.md) · [Возможности Windows](docs/windows.md) · [Руководство Linux](linux/README.md) · [Сообщить об ошибке](https://github.com/Ven4ru/Ven4Tools/issues)

[![Пять экранов Ven4Tools. Открыть галерею с ручным переключением](docs/screens/tour.gif)](docs/screens/win11-release8.md)

[01 Первый запуск](docs/screens/win11-release8.md) · [02 Лаунчер](docs/screens/Launcher-W11.md) · [03 Linux](docs/screens/linux-rc8.md) · [04 Оформление](docs/screens/north8.md) · [05 Отчёты](docs/screens/maintenance.md)

## Какой файл скачать

Выпуск от 20 декабря 2026 года. Ссылки ведут на конкретные версии. На [странице загрузок](https://ven4tools.ru/release-8.html) можно выбрать другую редакцию.

| Система | Файл | Как начать |
| --- | --- | --- |
| Windows 11 и обновлённая Windows 10, x64 | [Launcher 4.0.0 · EXE](https://github.com/Ven4ru/Ven4Tools/releases/download/launcher-v4.0.0/Ven4Tools.Setup-4.0.0.exe) · [Зеркало GitVerse](https://gitverse.ru/api/repos/Ven4ru/Ven4Tools/raw/branch/releases/Ven4Tools.Setup-4.0.0.exe) | Установите лаунчер и нажмите «Установить Ven4Tools». |
| Те же системы, запуск без лаунчера | [Клиент 8.0.0 · ZIP](https://github.com/Ven4ru/Ven4Tools/releases/download/v8.0.0/Ven4Tools-Client-8.0.0.zip) | Распакуйте весь архив и запустите `Ven4Tools.exe` от администратора. |
| Windows 10 x64 версий 20H1–22H2 без нужных системных обновлений | [Legacy 4.0.0 · EXE](https://cdn.ven4tools.ru/releases/legacy/Ven4Tools.Setup-4.0.0-win10legacy.exe) · [Зеркало GitVerse](https://gitverse.ru/api/repos/Ven4ru/Ven4Tools/raw/branch/releases/legacy/Ven4Tools.Setup-4.0.0-win10legacy.exe) | Используйте отдельный канал Legacy с клиентом 8.0.0. |
| Windows 7 SP1 | [Ven4Tools 7 Edition 2.0.0 · ZIP](https://cdn.ven4tools.ru/win7/Ven4Tools7-2.0.0.zip) | Распакуйте отдельную редакцию. У неё свой каталог и механизм обновления. |
| Ubuntu, Linux Mint и другие системы на базе Debian, x86-64 | [8.0.0 · DEB](https://github.com/Ven4ru/Ven4Tools/releases/download/linux-v8.0.0/ven4tools_8.0.0_amd64.deb) | Откройте пакет в установщике системы. |
| Fedora, x86-64 | [8.0.0 · RPM](https://github.com/Ven4ru/Ven4Tools/releases/download/linux-v8.0.0/ven4tools-8.0.0-1.x86_64.rpm) | Установите пакет через менеджер программ. |
| Linux x86-64, переносной запуск | [8.0.0 · tar.gz](https://github.com/Ven4ru/Ven4Tools/releases/download/linux-v8.0.0/Ven4Tools-Linux-8.0.0.tar.gz) | Распакуйте в доступную для записи папку и запустите `./ven4tools`. |

## Первые пять минут в Windows

1. **Откройте «Обзор»** и выберите один из шести наборов — для дома, работы, ноутбука, родителей, игр или разработки. Выбор набора только отмечает программы.
2. **Проверьте каталог в клиенте.** В [версии 35](Catalog/master.json) на дату выпуска 208 программ. Подборка «Популярные» сохраняет исходные категории. Через **Ctrl+K** можно найти действие или набор.
3. **Проверьте план и нажмите «Установить».** Очередь можно отложить. Если установка не удалась, откройте историю и повторите её.
4. **Настройте обслуживание.** Выберите день для отчёта о свободном месте, очереди и ошибках. Если клиент был закрыт, пропущенная проверка пройдёт при следующем запуске.

Перед переустановкой Windows мастер поможет собрать и проверить комплект на USB. Сохраните документы отдельно. При экспорте Wi-Fi пароли попадут в файлы в открытом виде. Храните носитель в безопасном месте.

**Launcher 4.0** устанавливает, находит, переносит и обновляет клиент. Если клиент уже есть, выберите «Найти клиент на диске». Полную загрузку можно приостановить и продолжить в том же сеансе. Для обновлений доступно зеркало GitVerse.

## Что доступно в Linux

В [каталоге Linux](Catalog/linux-catalog.json) 82 записи на дату выпуска. Набор доступных приложений зависит от дистрибутива и настроенных Flatpak и Snap. В клиенте можно собрать набор, обновить приложения, проверить диски и управлять автозагрузкой.

Клиент сам проверяет [новые выпуски](https://github.com/Ven4ru/Ven4Tools/releases/tag/linux-v8.0.0) при запуске. Установка и перезапуск требуют подтверждения. Перед заменой проверяются подпись списка SHA-256 и хеш файла. Для DEB и RPM система может запросить пароль администратора. [Подробнее об обновлениях и сборке](linux/README.md).

## Приватность

Статистика установок Windows добровольная. При согласии после подтверждённой успешной установки на ven4tools.ru отправляются код приложения из каталога и версия согласия. Сервер видит IP-адрес. В сообщении нет идентификатора устройства. Для отказа оставьте флажок снятым при установке или снимите его позже в настройках «Офлайн и приватность». Все функции останутся доступны.

[Условия согласия](https://ven4tools.ru/install-consent.html) · [Сетевые запросы и отчёты](docs/windows.md#приватность-и-данные) · [Сообщить об уязвимости](SECURITY.md)

## Исходный код и сборка

| Компонент | Исходники | Тег выпуска на GitHub |
| --- | --- | --- |
| Клиент Windows, WPF | [Ven4Tools](Ven4Tools/) | [v8.0.0](https://github.com/Ven4ru/Ven4Tools/tree/v8.0.0) |
| Лаунчер Windows | [Ven4Tools.Launcher](Ven4Tools.Launcher/) | [launcher-v4.0.0](https://github.com/Ven4ru/Ven4Tools/tree/launcher-v4.0.0) |
| Клиент Linux, Avalonia | [linux](linux/) | [linux-v8.0.0](https://github.com/Ven4ru/Ven4Tools/tree/linux-v8.0.0) |

Ветка `main` содержит текущий код. Чтобы воспроизвести конкретный выпуск, выберите тег своего компонента. Windows 7 Edition распространяется отдельно от этого решения. На [GitVerse](https://gitverse.ru/Ven4ru/Ven4Tools) ветка `releases` служит зеркалом файлов обновлений.

Для сборки под Windows установите .NET SDK 10 согласно [global.json](global.json). Из корня репозитория выполните

```powershell
dotnet build Ven4Tools/Ven4Tools.csproj -c Release
dotnet build Ven4Tools.Launcher/Ven4Tools.Launcher.csproj -c Release
dotnet test tests/Ven4Tools.Tests/Ven4Tools.Tests.csproj -c Release
```

[Участие в проекте](CONTRIBUTING.md) · [Лицензия MIT](LICENSE) · [Сторонние компоненты](THIRD-PARTY-NOTICES.md)
