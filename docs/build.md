# Сборка и тестирование

## Windows x64

Понадобятся .NET 9 SDK, Rust 1.90 или новее с инструментарием MSVC, Visual Studio Build Tools с C++ и Windows SDK.

```powershell
.\Build-Exe.bat --no-pause
```

Файл `dist/WTF-NetWatch.exe` включает сетевое ядро. При запуске приложение извлекает библиотеку в `%LOCALAPPDATA%\WtfNetWatch\native\<SHA256>` и проверяет её содержимое по хешу.

Команда для сборки в отдельный каталог:

```powershell
dotnet publish avalonia/WtfNetWatch.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o dist/candidate
```

## Linux x86_64

Понадобятся .NET 10 SDK, Rust 1.90 или новее, компилятор и OpenSSL 3. Для пакетирования используются `dpkg-deb`, `bsdtar`, `zstd` и `readelf`. CI собирает Linux-пакеты на Ubuntu 22.04 для совместимости с glibc 2.35 и новее.

```bash
sudo apt install build-essential pkg-config libssl-dev dpkg-dev libarchive-tools zstd desktop-file-utils
bash packaging/linux/build.sh
```

Пакеты и `SHA256SUMS` появятся в `dist/linux/`. CI проверяет установку пакета, сценарий автозапуска, сетевое ядро и отрисовку окна под Xvfb на Ubuntu, Debian и Arch.

## Тесты

```text
cargo fmt --manifest-path rust-core/Cargo.toml -- --check
cargo test --locked --manifest-path rust-core/Cargo.toml
cargo clippy --locked --manifest-path rust-core/Cargo.toml --all-targets -- -D warnings
cargo build --locked --release --manifest-path rust-core/Cargo.toml
```

Интеграционные тесты используют локальные HTTP/TLS-серверы и сетевые команды с адресами обратной петли. На Linux запустите `python3 tests/core_smoke.py`, на Windows — `py tests/core_smoke.py`.

У готовой сборки есть режим `--self-check <файл.json>` для проверки запуска ядра и получения результатов сетевых проб. Параметры `--shot <каталог> --shotwait 20 --shotsize 1200 800` сохраняют снимки страниц для проверки отрисовки.
