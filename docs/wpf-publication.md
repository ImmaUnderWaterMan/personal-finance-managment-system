# Публикация WPF-клиента

Для сборки нужны Windows, .NET SDK 10 (проверено 10.0.405) и доступ к NuGet. Готовый файл решения `personal-finance-managment-system.slnx` содержит все десять проектов; решение открывается в Visual Studio после клонирования.

## Исполняемая версия Windows x64

Из корня репозитория:

```powershell
dotnet --version
pwsh -NoProfile -File scripts/Publish-Wpf.ps1
```

Результат — `artifacts/publish/wpf-win-x64/PersonalFinance.Wpf.exe` и соседние файлы. Сборка `Release`, режим `self-contained`, среда .NET включена. Получателю клиента SDK и отдельно установленная среда .NET не требуются. Публикация не объединяет файлы в один EXE: передаётся **вся папка**, включая подкаталоги.

Скрипт восстанавливает зависимости, публикует клиент и создаёт `package-manifest.json` с версией SDK и SHA-256 файлов. Для следующей публикации укажите новую пустую папку; существующие файлы скрипт не удаляет:

```powershell
pwsh -NoProfile -File scripts/Publish-Wpf.ps1 -OutputDirectory ./artifacts/publish/wpf-next
Compress-Archive -Path ./artifacts/publish/wpf-next -DestinationPath ./artifacts/PersonalFinance.Wpf-win-x64.zip
```

Параметр `-NuGetConfig` позволяет явно выбрать конфигурацию источников пакетов. Проверка чистого развёртывания использовала только nuget.org и новые каталоги кэша. Проверенная архитектура — `win-x64`.

## Запуск у получателя

1. Распакуйте всю папку клиента.
2. Запустите API и PostgreSQL по [README](../README.md) либо [инструкции Docker](docker-deployment.md). Ожидается ответ `status: ok` от `http://localhost:5080/health`.
3. Запустите `PersonalFinance.Wpf.exe`, зарегистрируйте учебный аккаунт и войдите.
4. Выполните [демонстрационный сценарий](defense-scenario.md).

Другой адрес API задаётся для процесса клиента:

```powershell
$env:PERSONAL_FINANCE_API_URL = 'http://localhost:5081'
& './PersonalFinance.Wpf.exe'
```

На сервере настройте соответствующий адрес прослушивания. Клиент не содержит PostgreSQL, строку подключения, пароль пользователя или готовую сессию. Для сетевого использования необходима настройка HTTPS; [ограничения безопасности](security-and-reliability.md) сохраняются.

## Проверка готового пакета

09.12.2026 запущен настоящий опубликованный EXE. Пользователь вручную выполнил регистрацию, перезапуск клиента и вход. Через интерфейс созданы счёт, категория, доход, расход и бюджет; изменение лимита и отчёт проверены. Баланс — 1300 ₽, разница доходов и расходов — 300 ₽. Загрузка `coreclr.dll` из самой папки публикации подтверждена отдельно. Затем пакет пересобран из чистой опубликованной `main` (`d2f4ddb`); исходники и версия встроенного runtime совпадают с UI-сценарием. Результат: [wpf-verification.json](evidence/issue-08/wpf-verification.json), сведения об архиве: [package-verification.json](evidence/issue-08/package-verification.json).

Основание режима публикации: [Microsoft — развёртывание .NET](https://learn.microsoft.com/en-us/dotnet/core/deploying/).
