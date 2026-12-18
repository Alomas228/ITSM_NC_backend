# Демонстрационный стенд API на Render

В текущем API используется .NET 10, авторизация через внешний Keycloak (`student-service`). PostgreSQL пока не требуется для `GET /api/auth/me`: контекст зарегистрирован, но не используется этим методом. Миграций нет. Не создавайте БД только ради проверки входа.

## 1. Подготовка репозитория

Перенесите изменения из архива в существующий репозиторий (не заменяйте папку `.git`). Dockerfile и .dockerignore лежат рядом с `ItsmNc.Api.slnx`. Проверьте diff, затем самостоятельно закоммитьте и отправьте изменения в `main`.

## 2. Render Dashboard → New → Web Service

- Source: ваш репозиторий backend.
- Name: `itsm-nc-backend` (если имя доступно).
- Language: Docker.
- Branch: `main` (или выбранная ветка демонстрации).
- Region: Frankfurt, если доступен.
- Root Directory: пусто.
- Dockerfile Path: `./Dockerfile`.
- Docker Build Context Directory (если поле доступно): `.`.
- Compute: Free для демонстрации.
- Advanced → Health Check Path: `/health`.
- Docker Command: пусто (используется ENTRYPOINT).
- Environment Variables: `Swagger__Enabled` = `true`. `ASPNETCORE_URLS` = `http://0.0.0.0:10000` можно оставить, если уже добавили; Dockerfile и без него слушает порт 10000. Не меняйте PORT на другой без настройки порта приложения. `RENDER` автоматически задаётся Render.
- Нажмите Deploy web service. Дождитесь статуса Live и скопируйте фактический HTTPS-адрес сервиса.

Docker запускает Production; Swagger включён только явным флагом или в Development. Render сам завершает TLS и перенаправляет внешние HTTP-запросы на HTTPS. Вне Render сохраняется прежний middleware HTTPS. Не используйте RENDER=true на публичном сервере без HTTPS-прокси. `/health` проверяет только доступность процесса, не состояние Keycloak и БД. API остаётся защищённым JWT.

## 3. Проверка

18 декабря 2026 года на `https://itsm-nc-backend.onrender.com` подтверждены ответы 200 для `/health` и Swagger, а также 401 без токена для `/api/auth/me`. Новый образ с журналом доступа и исправленными зависимостями проверен локально в Docker. Для публикации этой версии нужен новый деплой.

- `/health`: HTTP 200 и `{"status":"ok"}`.
- `/swagger/index.html`: интерфейс Swagger.
- `/openapi/v1.json`: документ OpenAPI.
- `/api/auth/me` без токена: HTTP 401.

## 4. Вход через Keycloak

При проверке 18 декабря у клиента `student-service` были зарегистрированы локальные адреса. Callback Swagger и Web Origin для `https://itsm-nc-backend.onrender.com` в Keycloak отсутствовали. Попросите администратора учебного Keycloak добавить, не удаляя существующие записи, точные значения для вашего фактического домена:

- Valid Redirect URIs: `https://itsm-nc-backend.onrender.com/swagger/oauth2-redirect.html`
- Web Origins: `https://itsm-nc-backend.onrender.com`

Не используйте `*` и не помещайте client_secret в Swagger. После согласования откройте Swagger → Authorize → Keycloak OAuth2, оставьте `student-service`, scopes openid/profile/email, client_secret пустым. Выполните `GET /api/auth/me`. Ожидается 200 для действительного токена с ролью этого клиента, 403 для действительного токена без роли и 401 без токена или с неверным токеном. До регистрации callback возможна ошибка `Invalid parameter: redirect_uri`; это не ошибка сборки Docker.

## 5. Локальная проверка Docker (при наличии Docker Desktop)

Из корня репозитория:

```powershell
docker build -t itsm-nc-api .
docker run --rm -p 127.0.0.1:10000:10000 -e RENDER=true -e Swagger__Enabled=true itsm-nc-api
```

В другом терминале: `Invoke-RestMethod http://localhost:10000/health`. Здесь RENDER=true используется только для имитации прокси на loopback, не для публичного HTTP. Для настоящего входа локальный адрес также должен быть зарегистрирован в Keycloak; существующий Visual Studio HTTPS-профиль не изменён.

## 6. Следующие шаги (не входят в эту итерацию)

Подключить отдельно размещённый frontend, согласовать его точный origin для CORS API и callback/origin в Keycloak. При реализации операций БД создать отдельную PostgreSQL и задать `ConnectionStrings__AuthDatabase` в Render в формате Npgsql `Host=...;Port=5432;Database=...;Username=...;Password=...` с подходящими параметрами TLS. Не хранить секреты в Git. Использовать только тестовые данные и ограниченные учётные записи. После демонстрации отключить Swagger, если публичное описание API больше не нужно. Free-инстанс засыпает при простое; это не production-стенд 24/7.
