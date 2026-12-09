# Запуск API и PostgreSQL в Docker

Конфигурация рассчитана на Docker Engine с командой `docker compose` и Linux-контейнеры. WPF запускается отдельно в Windows. 06.12.2026 успешно выполнены сборка образа, запуск API и PostgreSQL и 18 проверок контейнерного развёртывания. Результаты сохранены в [evidence/docker-verification.json](evidence/docker-verification.json).

1. В корне репозитория скопируйте `.env.example` в `.env`.
2. Замените `POSTGRES_PASSWORD` собственным длинным случайным паролем из букв и цифр. Значение включается в строку подключения Npgsql; точку с запятой и переводы строк не используйте. `.env` исключён из Git и контекста сборки.
3. Убедитесь, что порт 5080 свободен. При необходимости измените `PERSONAL_FINANCE_API_PORT` в `.env` и `PERSONAL_FINANCE_API_URL` для запуска WPF.
4. Выполните в корне репозитория:

```powershell
docker compose config --quiet
docker compose up -d --build
docker compose ps
Invoke-RestMethod http://localhost:5080/health
```

Ожидаемый ответ `/health`: `status: ok`. Проверка БД выполняется API, а не только состоянием процесса. `docker compose config` без `--quiet` может вывести секреты, поэтому его вывод не публикуйте.

PostgreSQL 18 использует именованный том `pg_data` в `/var/lib/postgresql`. Инициализационное монтирование SQL удалено. Схему создаёт и обновляет отдельный сервис `migrate` командой API `--migrate`; файлы включены в образ. Он ожидает готовности PostgreSQL, а `api` — его завершения с кодом 0. Повтор использует журнал `public.schema_migrations`; существующая схема 001–005 принимается после проверки без удаления данных. Существующая локальная БД автоматически в контейнер не переносится. Подробности: [database-migrations.md](database-migrations.md).

API доступен только на loopback-интерфейсе Windows. PostgreSQL не публикует порт хоста. При регистрации через WPF будет создан новый пользователь в контейнерной БД. Cookie-ключи API сохраняются в `api_keys`; это позволяет сохранять возможность расшифровки cookie после замены контейнера. В Production Swagger выключен; для проверки используйте `/health` и WPF. До подключения Docker остановите локально запущенный API на порту 5080.

```powershell
dotnet run --project src/PersonalFinance.Wpf
docker compose logs --tail 100 api migrate db
docker compose stop
```

Контрольный сценарий после запуска: зарегистрироваться, создать счёт, добавить доход и расход, задать бюджет, сформировать отчёт, перезапустить сервисы и проверить сохранность данных. Регистрация, счета, категории, операции, бюджеты и отчёты проверены через HTTP API. Пересоздание обоих контейнеров сохранило данные и действующий сеанс; резервная копия восстановлена в отдельную временную БД. Сам интерфейс WPF в этой проверке не запускался.

Для резервной копии в двоичном формате используйте перенаправление внутри контейнера, затем `docker compose cp` (PowerShell старых версий может повредить двоичный поток при `>` на хосте):

```powershell
docker compose exec -T db sh -c 'pg_dump -U "$POSTGRES_USER" -d "$POSTGRES_DB" -Fc -f /tmp/personal_finance.dump'
docker compose cp db:/tmp/personal_finance.dump ./personal_finance.dump
```

Проверять восстановление следует в отдельной БД. Обычная остановка и `docker compose down` сохраняют именованные тома. Удаление томов уничтожает данные и не требуется для штатного перезапуска. Для доступа за пределами этого компьютера потребуется отдельная настройка HTTPS, защиты секретов и сетевого доступа.

## Обновление существующего тома

Не удаляйте `pg_data` для получения новой схемы. Сначала остановите запись из WPF и API, сохраните версию приложения и сделайте backup. При ошибке любой команды дальше не переходите.

```powershell
docker compose stop api
docker compose exec -T db sh -c 'pg_dump -U "$POSTGRES_USER" -d "$POSTGRES_DB" -Fc -f /tmp/personal_finance_before_v6.dump'
if ($LASTEXITCODE -ne 0) { throw 'Backup не создан; обновление отменено.' }
docker compose exec -T db pg_restore --list /tmp/personal_finance_before_v6.dump
if ($LASTEXITCODE -ne 0) { throw 'Backup не читается; обновление отменено.' }
docker compose cp db:/tmp/personal_finance_before_v6.dump ./personal_finance_before_v6.dump
if ($LASTEXITCODE -ne 0) { throw 'Backup не скопирован; обновление отменено.' }
```

До обновления проверьте восстановление в отдельную пустую БД по следующему разделу. Сохраните dump вне контейнера и Git. Затем:

```powershell
docker compose build api migrate
if ($LASTEXITCODE -ne 0) { throw 'Образы не собраны.' }
docker compose run --rm migrate
if ($LASTEXITCODE -ne 0) { throw 'Миграции не выполнены; API не запускать.' }
docker compose up -d api
if ($LASTEXITCODE -ne 0) { throw 'API не запущен; проверьте журнал migrate.' }
docker compose logs --tail 50 migrate
Invoke-RestMethod http://localhost:5080/health
```

Текущая версия — 6; повтор команды миграций даёт «применено 0». Запуск `up` может повторно вызвать сервис `migrate`, что также безопасно. После обновления проверьте журнал версий в pgAdmin либо `psql`, счета, категории, операции, бюджеты и контрольный отчёт. Обычный API не выполняет DDL сам, а ошибка отдельного `migrate` блокирует его старт через Compose.

## Восстановление после сбоя

При ошибке миграции API остаётся остановленным; незавершённый запуск откатывается. После устранения причины повторите процедуру. Если нужен возврат к dump, восстановите его в новую БД, сохранив прежнюю:

```powershell
docker compose exec -T db sh -c 'createdb -U "$POSTGRES_USER" personal_finance_recovered_v5'
if ($LASTEXITCODE -ne 0) { throw 'Имя БД занято или нет права создания; восстановление остановлено.' }
docker compose exec -T db sh -c 'pg_restore -U "$POSTGRES_USER" -d personal_finance_recovered_v5 --no-owner --no-acl --single-transaction --exit-on-error /tmp/personal_finance_before_v6.dump'
if ($LASTEXITCODE -ne 0) { throw 'Восстановление не выполнено; API не запускать.' }
docker compose exec -T db sh -c 'psql -U "$POSTGRES_USER" -d personal_finance_recovered_v5 -c "SELECT count(*) FROM public.users; SELECT count(*) FROM public.accounts; SELECT count(*) FROM public.categories; SELECT count(*) FROM public.transactions; SELECT count(*) FROM public.budgets;"'
```

Если контейнер пересоздан, сначала верните сохранённый файл командой `docker compose cp ./personal_finance_before_v6.dump db:/tmp/personal_finance_before_v6.dump`. Для пробного восстановления используйте свободное имя новой БД. Сверьте строки и значения с контрольным состоянием. Для переключения задайте новую БД в `PERSONAL_FINANCE_DB` сервисов `api` и `migrate` через локальный Compose override. Пароль подставляйте из `.env`, не записывайте его в отслеживаемый YAML. Пример значения: `Host=db;Port=5432;Database=personal_finance_recovered_v5;Username=personal_finance;Password=${POSTGRES_PASSWORD}`.

Запускайте соответствующую восстановленной схеме версию приложения. Текущая версия при следующем запуске `migrate` снова предложит обновление до 6. Автоматического downgrade нет; журнал не очищается ради обхода проверки. Прежняя БД и backup сохраняются до проверки восстановления.

## Проверка миграций

09.12.2026 механизм проверен на локальном PostgreSQL и отдельном контейнерном окружении. Для Docker использованы самостоятельный Compose-проект, тестовый пароль, отдельные тома и синтетические данные пяти таблиц. Проверены принятие старой схемы, неизменность значений, пустая БД, повтор, чтение dump, восстановление, обновление восстановленной БД и запрет старта API при неуспешной миграции. Результаты: [issue-06/docker-verification.json](evidence/issue-06/docker-verification.json). Рабочие контейнеры и пользовательская БД не изменялись.

## Контрольный сценарий WPF

06.12.2026 пользователь вручную зарегистрировал тестовый аккаунт, затем в WPF созданы счёт с начальным остатком 1000 ₽, расход 200 ₽, доход 500 ₽ и бюджет 300 ₽. Проверены баланс 1300 ₽, остаток бюджета 100 ₽ и отчёт за 06–31 декабря с разницей доходов и расходов 300 ₽. После пересоздания API и PostgreSQL сохранены данные и действующий сеанс; кнопка «Обновить» повторно загрузила отчёт. Результат: [wpf-docker-verification.json](evidence/wpf-docker-verification.json).

Для комплекта сдачи подготовлена отдельная демонстрационная резервная копия: один учебный пользователь, два счёта, девять категорий, две операции и один бюджет. Учётные данные заменены демонстрационными; данные остальных пользователей не включены. Восстановление проверено в отдельной временной БД. См. [demo-backup-verification.json](evidence/demo-backup-verification.json). Файл backup не включается в Git.

## Воспроизводимость из чистого клона

SDK сборочного образа закреплён как `mcr.microsoft.com/dotnet/sdk:10.0.405`. В issue #8 выполнена сборка `--pull --no-cache` из нового HTTPS-клона, с отдельным `.env` и пустым томом. Проверены 26 сценариев: функции API, пересоздание `db`, `migrate` и `api`, сохранение данных и cookie, backup/restore и работа API на восстановленной БД. Locale стандартного PostgreSQL 18-образа проверена отдельным запросом для кириллицы.

Материалы: [пустой том](evidence/issue-08/container-preparation.json), [контейнерный сценарий](evidence/issue-08/docker-verification.json). Границы проверки кандидата и последующий контроль опубликованной `main` описаны в [deployment-verification.md](deployment-verification.md).
