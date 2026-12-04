<div align="center">
  <img src="packaging/linux/wtf-netwatch.svg" width="72" height="72" alt="Значок WTF NetWatch">
  <h1>WTF NetWatch</h1>
  <p><strong>Мониторинг интернета и диагностика сбоев сети</strong></p>
  <p>
    <a href="https://github.com/AlexFirst404/wtf-netwatch/actions/workflows/windows.yml"><img src="https://github.com/AlexFirst404/wtf-netwatch/actions/workflows/windows.yml/badge.svg?branch=main" alt="Проверки Windows"></a>
    <a href="https://github.com/AlexFirst404/wtf-netwatch/actions/workflows/linux.yml"><img src="https://github.com/AlexFirst404/wtf-netwatch/actions/workflows/linux.yml/badge.svg?branch=main" alt="Проверки Linux"></a>
  </p>
  <p><a href="#скачать">Скачать</a> · <a href="#возможности">Возможности</a> · <a href="docs/diagnostics.md">Диагностика</a> · <a href="docs/build.md">Сборка</a></p>
</div>

NetWatch показывает доступность интернета, задержку и историю инцидентов. Если сеть ведёт себя нестабильно, приложение проверяет DNS, HTTPS, маршруты и прокси, сохраняет результаты и подсказывает, что проверить дальше. Интерфейс работает на Avalonia, сетевое ядро написано на Rust.

## Скачать

| Система x86_64 | Файл v4.5 | Установка или запуск |
| --- | --- | --- |
| Windows 10/11 | [WTF-NetWatch.exe](https://github.com/AlexFirst404/wtf-netwatch/releases/download/v4.5/WTF-NetWatch.exe) | Запустите EXE |
| Debian 12/13 и Ubuntu 22.04/24.04/26.04 | [.deb](https://github.com/AlexFirst404/wtf-netwatch/releases/download/v4.5/wtf-netwatch_4.5.0-1_amd64.deb) | `sudo apt install ./wtf-netwatch_4.5.0-1_amd64.deb` |
| Arch Linux | [.pkg.tar.zst](https://github.com/AlexFirst404/wtf-netwatch/releases/download/v4.5/wtf-netwatch-4.5.0-1-x86_64.pkg.tar.zst) | `sudo pacman -U ./wtf-netwatch-4.5.0-1-x86_64.pkg.tar.zst` |

После установки на Linux откройте **WTF NetWatch** в меню приложений или выполните `wtf-netwatch`. Для графического окна нужна сессия X11 или XWayland. Значок в трее доступен в окружениях с поддержкой StatusNotifierItem. В готовые сборки уже входят .NET и сетевое ядро.

[Релиз v4.5](https://github.com/AlexFirst404/wtf-netwatch/releases/tag/v4.5) · [Контрольные суммы SHA-256](https://github.com/AlexFirst404/wtf-netwatch/releases/download/v4.5/SHA256SUMS) · [Все версии](https://github.com/AlexFirst404/wtf-netwatch/releases)

## Возможности

- **Мониторинг сети.** Лента доступности, графики задержки, уведомления и история инцидентов.
- **Диагностика подключения.** Проверка DNS, TCP, TLS и HTTP. Контекст сетевых интерфейсов, маршрутов, VPN и настроенного прокси.
- **Ручные проверки.** Ping, трассировка, разбор URL по этапам, замер стабильности и скорости с оценкой задержки под нагрузкой.
- **Локальные журналы.** Подробные измерения в JSONL и CSV, экспорт отчёта и настройки срока хранения.
- **Интеграция с рабочим столом.** Автозапуск, собственные уведомления и системный трей.

![Вкладка «Проверки» в NetWatch на Linux с диагностикой сайтов и полем запуска ручных тестов](docs/images/netwatch-linux.png)

## Настройки и журналы

| Система | Настройки | Журналы |
| --- | --- | --- |
| Windows | `settings.ini` рядом с EXE | `logs\` рядом с EXE |
| Linux | `~/.config/wtf-netwatch/settings.ini` | `~/.local/state/wtf-netwatch/logs` |

На Windows приложение использует `%LOCALAPPDATA%\WtfNetWatch`, если рядом с EXE нет права записи. На Linux пути можно переопределить через `XDG_CONFIG_HOME` и `XDG_STATE_HOME`.

## Разработка

| Каталог | Содержимое |
| --- | --- |
| [`rust-core/`](rust-core/) | Мониторинг, сетевые пробы и диагностика |
| [`avalonia/`](avalonia/) | Окно приложения, трей и уведомления |
| [`src/`](src/) | Настройки, отчёты и связь интерфейса с ядром |
| [`packaging/linux/`](packaging/linux/) | Сборка, упаковка и проверка Linux |

Команды сборки и тестов есть в [инструкции для разработчиков](docs/build.md). Ошибки и предложения можно оставить в [Issues](https://github.com/AlexFirst404/wtf-netwatch/issues). К сообщению об ошибке полезно приложить версию NetWatch, ОС, шаги воспроизведения и нужные строки журнала без личных сетевых данных.
