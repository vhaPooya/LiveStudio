# LiveStudio

پروژه آغازین پلتفرم مدیریت حرفه‌ای YouTube Live با .NET 10 و Blazor.

## پیش‌نیازها
- .NET 10 SDK
- دسترسی اینترنت برای دریافت NuGet packages

## اجرا

1. API را اجرا کنید:

```bash
dotnet run --project src/LiveStudio.Api
```

API: `http://localhost:5080`  
Health: `http://localhost:5080/health`  
OpenAPI (Development): `http://localhost:5080/openapi/v1.json`

2. داشبورد را در ترمینال دیگر اجرا کنید:

```bash
dotnet run --project src/LiveStudio.Web --urls http://localhost:5200
```

Dashboard: `http://localhost:5200`

## اتصال Google OAuth و YouTube

1. در Google Cloud یک OAuth Client از نوع **Web application** بسازید و YouTube Data API v3 را فعال کنید.
2. Authorized redirect URI را دقیقاً برابر مقدار `GoogleOAuth__RedirectUri` قرار دهید. مقدار پیش‌فرض توسعه:
   `http://localhost:5080/api/v1/youtube/oauth/callback`
3. مقادیر زیر را از طریق User Secrets یا Environment Variables تنظیم کنید؛ Secret را در appsettings یا Git قرار ندهید:

```bash
dotnet user-secrets init --project src/LiveStudio.Api
dotnet user-secrets set "GoogleOAuth:ClientId" "YOUR_CLIENT_ID" --project src/LiveStudio.Api
dotnet user-secrets set "GoogleOAuth:ClientSecret" "YOUR_CLIENT_SECRET" --project src/LiveStudio.Api
dotnet user-secrets set "GoogleOAuth:RedirectUri" "http://localhost:5080/api/v1/youtube/oauth/callback" --project src/LiveStudio.Api
```

3. API و داشبورد را اجرا کنید؛ از داشبورد روی «اتصال حساب یوتیوب» بزنید. پس از تأیید دسترسی، توکن‌ها با ASP.NET Core Data Protection رمزنگاری و در SQLite ذخیره می‌شوند.

OAuth از Authorization Code Flow با PKCE (S256)، state یک‌بارمصرف و اعتبار ۱۰ دقیقه‌ای استفاده می‌کند. Refresh token برای تمدید access token استفاده می‌شود. کلیدهای Data Protection باید در محیط پایدار و با دسترسی محدود نگهداری و در استقرار چند replica مشترک شوند.

Scopeها شامل `youtube.readonly` برای خواندن کانال و `youtube` برای عملیات مدیریت Broadcast هستند. ساخت Broadcast از API واقعی `liveBroadcasts.insert` استفاده می‌کند (هزینه سهمیه معمول این درخواست ۵۰ واحد است)؛ فهرست‌گیری از `liveBroadcasts.list` استفاده می‌کند. ساخت Broadcast به‌صورت پیش‌فرض Private است. سهمیه روزانه پروژه در Google Cloud Console قابل مشاهده است.

**محدودیت‌های نسخه فعلی:** این Starter تک‌اتصالی است و هنوز احراز هویت کاربران LiveStudio، جداسازی tenant، مدیریت چند کانال، عملیات bind/transition و migrationهای نسخه‌بندی‌شده را ندارد. برای محیط Production باید این موارد، HTTPS، ذخیره پایدار کلیدهای Data Protection و سیاست پشتیبان‌گیری تکمیل شوند. در نسخه فعلی ساخت اولیه دیتابیس با `EnsureCreated` انجام می‌شود؛ برای Production باید به Migrationهای نسخه‌بندی‌شده تبدیل شود.

## وضعیت فعلی
- Solution چندپروژه‌ای
- مدل‌های پایه کانال و Broadcast
- DbContext و پیکربندی SQLite
- OAuth واقعی Google با PKCE و callback، رمزنگاری tokenها در دیتابیس و تمدید access token
- دریافت کانال متصل و فهرست/ایجاد واقعی YouTube Live Broadcast
- API وضعیت سرویس و قراردادهای YouTube
- داشبورد Blazor فارسی و واکنش‌گرا با اتصال به API

## توجه
این نسخه Starter است و هنوز محصول کامل یا آماده Production نیست. پیش از استقرار عمومی باید احراز هویت، OAuth واقعی، مجوزها، رمزنگاری Tokenها، Migrationها و تست‌های امنیتی تکمیل شوند.

## YouTube channel API

After connecting a YouTube account, retrieve the connected channel profile and public statistics with:

`GET /api/v1/youtube/channel`

The response includes channel ID, title, description, custom URL, thumbnail, creation date, country, subscriber count (when visible), view count, and video count. Broadcast listing is available at `GET /api/v1/youtube/broadcasts`.

### Local OAuth configuration

Do not commit OAuth credentials. Configure these environment variables for the API process:

- `GoogleOAuth__ClientId`
- `GoogleOAuth__ClientSecret`
- `GoogleOAuth__RedirectUri`

The redirect URI must exactly match the authorized redirect URI in Google Cloud Console. The SQLite database and ASP.NET Data Protection keys are local runtime data and are intentionally excluded from source archives.
