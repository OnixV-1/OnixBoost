<div align="center">

<img src="assets/logo-mark.png" width="96" alt="OnixV Soft"/>

# OnixV · SOFT

> Soft by OnixV — formerly **OnixBoost**

**Доступ к выбранным сервисам — без VPN на весь компьютер.**  
Windows 10/11 · версия **1.0**

Включайте Discord, YouTube, Telegram и ИИ (ChatGPT / Claude / Cursor…) одной кнопкой.

<p>
  <img src="OnixBoost/Assets/icon-discord.png" width="46" alt="Discord" title="Discord"/>
  &nbsp;&nbsp;&nbsp;&nbsp;
  <img src="OnixBoost/Assets/icon-youtube.png" width="46" alt="YouTube" title="YouTube"/>
  &nbsp;&nbsp;&nbsp;&nbsp;
  <img src="OnixBoost/Assets/icon-telegram.png" width="46" alt="Telegram" title="Telegram"/>
  &nbsp;&nbsp;&nbsp;&nbsp;
  <img src="OnixBoost/Assets/icon-ai.png" width="46" alt="AI" title="ИИ"/>
</p>

<p>
  <a href="https://github.com/OnixV-1/OnixBoost/releases/latest"><img alt="Версия" src="https://img.shields.io/github/v/release/OnixV-1/OnixBoost?style=for-the-badge&labelColor=050505&color=C8B896&display_name=release&label=%D0%B2%D0%B5%D1%80%D1%81%D0%B8%D1%8F"></a>
  <a href="https://github.com/OnixV-1/OnixBoost/releases"><img alt="Скачиваний" src="https://img.shields.io/github/downloads/OnixV-1/OnixBoost/total?style=for-the-badge&labelColor=050505&color=5CC494&label=%D1%81%D0%BA%D0%B0%D1%87%D0%B8%D0%B2%D0%B0%D0%BD%D0%B8%D0%B9"></a>
  <img alt="Windows" src="https://img.shields.io/badge/Windows-10%20%2F%2011-0078D6?style=for-the-badge&labelColor=050505">
  <a href="LICENSE"><img alt="Лицензия" src="https://img.shields.io/badge/license-source--available-8B9BB4?style=for-the-badge&labelColor=050505"></a>
</p>

<p>
  <a href="https://github.com/OnixV-1/OnixBoost/releases/latest/download/OnixV-Soft-Setup.exe"><img alt="Windows Setup" src="https://img.shields.io/badge/Windows%20Setup.exe-C8B896?style=for-the-badge&logo=windows&logoColor=white"></a>
</p>

<img src="assets/onixboost-ui.png" width="460" alt="OnixV · SOFT — Discord, YouTube, Telegram, ИИ">

<p>
  <img src="assets/setup-ui.png" width="420" alt="Мастер установки OnixV · SOFT">
</p>

</div>

> [!CAUTION]
> Скачивайте только с официальных [Releases](https://github.com/OnixV-1/OnixBoost/releases). Сторонние сборки не проверяем.

> [!WARNING]
> Для Discord используется [WinDivert](https://reqrypt.org/windivert.html) — нужны права администратора.

## Содержание

- [Возможности](#возможности)
- [Требования](#требования)
- [Установка](#установка)
- [Как пользоваться](#как-пользоваться)
- [Как это работает](#как-это-работает)
- [Безопасность и приватность](#безопасность-и-приватность)
- [Решение проблем](#решение-проблем)
- [Частые вопросы](#частые-вопросы)
- [Исходный код и сборка](#исходный-код-и-сборка)
- [Лицензия](#лицензия)

---

## Возможности

| Сервис | Что получает пользователь |
|--------|---------------------------|
| **Discord** | Чаты, голос и демонстрация экрана в клиенте Discord |
| **YouTube** | Видео и Shorts в Chrome / Edge |
| **Telegram** | Десктопный Telegram |
| **ИИ** | ChatGPT, Claude, Gemini, Grok, Cursor, Copilot… в браузере |

Выберите нужные тумблеры → нажмите кнопку питания. Несколько сервисов можно держать включёнными сразу. Обновления — кнопкой **Обновить**.

Опционально: автозапуск с Windows и «сразу включать выбранные сервисы» при старте.

---

## Требования

- Windows 10 / 11 (x64)
- Права администратора
- Интернет при первом запуске
- Для YouTube / ИИ — Chrome или Edge

---

## Установка

1. Скачайте [OnixV-Soft-Setup.exe](https://github.com/OnixV-1/OnixBoost/releases/latest/download/OnixV-Soft-Setup.exe).
2. Установите и запустите **от имени администратора**.
3. Рекомендуемый путь: `C:\OnixV-Soft` (латиница, без кириллицы).

---

## Как пользоваться

1. Включите тумблеры нужных сервисов (Discord / YouTube / Telegram / ИИ).
2. Нажмите большую кнопку питания.
3. Дождитесь зелёных статусов под кнопкой.
4. Для YouTube / ИИ один раз перезапустите браузер после включения.
5. Повторное нажатие питания выключает всё.

---

## Как это работает

Каждый сервис — отдельный профиль.

| Сервис | Как работает |
|--------|--------------|
| **Discord** | Soft DPI (winws + WinDivert) |
| **YouTube / ИИ** | mixed-прокси + системный PAC |
| **Telegram** | selective TUN (wintun) |

> **winws** — DPI-обход (Flowseal / bol-van zapret).  
> **PAC** — автонастройка прокси для браузера.

---

## Безопасность и приватность

- Права администратора нужны для сетевых фильтров и TUN.
- Для Discord используется [WinDivert](https://reqrypt.org/windivert.html); лицензии — в [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
- OnixBoost не читает файлы, переписки, экран, буфер обмена или локальные данные приложений.
- При активном профиле обрабатываются только сетевые пакеты выбранных сервисов.
- Нет MITM-расшифровки TLS/QUIC; содержимое трафика не сохраняется.
- Локальный `onixboost.log` — только служебные сообщения, можно удалить вручную.

| Назначение | Источник |
|------------|----------|
| Проверка обновлений | GitHub Releases |
| Списки IP Discord | публичные списки (см. [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)) |
| Профили Soft | поставляются с приложением |
| Проверка Online | публичные endpoint’ы выбранного сервиса |

Уязвимости — через [SECURITY.md](SECURITY.md), не через публичные Issues.

---

## Решение проблем

| Проблема | Что сделать |
|----------|-------------|
| Антивирус удаляет файлы | Исключения для папки установки |
| Сервис не становится Online | Выключите питание → 5–10 сек → включите снова |
| YouTube / ChatGPT не открываются | Перезапустите браузер после включения; проверьте системный прокси/PAC |
| Discord не подключается | Перезапустите Discord после включения |
| Ошибка при установке | Путь латиницей: `C:\OnixBoost` |
| Интернет странно ведёт себя | Выключите питание или выход из трея |

---

## Частые вопросы

### Это VPN?

Нет. VPN гонит весь (или почти весь) трафик через чужой сервер. OnixBoost так не делает: меняется доступ только к выбранным сервисам, остальной трафик идёт как обычно, пинг игр и скорость «остального интернета» не через наш туннель.

### Антивирус или SmartScreen ругается — это нормально?

Часто да. Для Discord используется драйвер [WinDivert](https://reqrypt.org/windivert.html), и часть антивирусов считает перехват пакетов подозрительным — обычно это ложное срабатывание. Добавьте папку установки в исключения. Если Windows пишет «защитила ваш компьютер» — «Подробнее» → «Выполнить в любом случае». Качайте только с официальных [Releases](https://github.com/OnixV-1/OnixBoost/releases).

### Чем ИИ отличается от YouTube / Discord?

Профиль **ИИ** — отдельный: браузерный доступ к ChatGPT, Claude, Gemini, Grok, Cursor, Copilot и другим. Обычный DPI-обход сам по себе часто не помогает, если сервис режет пользователей по IP из РФ — для этого как раз нужен отдельный профиль, а не «ещё одна стратегия zapret».

### Повлияет ли это на игры?

Нет. Системный маршрут по умолчанию для остального трафика не меняется.

### Почему не все конфигурации в репозитории?

Клиент — source-available. Серверные endpoint’ы, ключи и runtime-секреты в публичную лицензию не входят.

---

## Исходный код и сборка

Клиент и установщик: Avalonia / .NET 8.

```bash
dotnet publish OnixBoost/OnixBoost.csproj -c Release -f net8.0-windows -r win-x64 --self-contained true
```

| Файл / папка | Назначение |
|--------------|------------|
| `OnixBoost/` | Приложение |
| `OnixBoost.Setup/` | Установщик |
| `OnixBoost/packaging/` | Скрипты релиза |
| `assets/` | Логотипы и скриншот |
| `LICENSE` | Условия использования |
| `THIRD-PARTY-NOTICES.md` | Сторонние компоненты |
| `SECURITY.md` | Уязвимости |

---

## Лицензия

OnixBoost — проприетарная **source-available** лицензия.  
Полные условия — в [LICENSE](LICENSE).

- Можно использовать официальные сборки для личных целей.
- Можно изучать публичный исходный код.
- Нельзя распространять изменённые, пересобранные или неполные версии.
- Серверные endpoint’ы, ключи и runtime-конфигурации не входят в публичную лицензию.

Баги и идеи — [Issues](https://github.com/OnixV-1/OnixBoost/issues) ·  
Уязвимости — [SECURITY.md](SECURITY.md)
