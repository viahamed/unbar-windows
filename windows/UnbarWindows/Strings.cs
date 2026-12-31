using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;

namespace UnbarWindows
{
    // UI strings (FA/EN): the single source for every user-facing
    // label. Keys and {n} / {tcp} / {size} placeholders must stay in
    // sync between the two dictionaries (windows/check_static.py
    // enforces parity and that every key is referenced).
    //
    // Usage: Strings.Get("nav_home") returns the label in the effective
    // language; Strings.F("nt_suggest", "tcp", tcp, "size", size) fills
    // named {placeholders}. Server names, zones, resolver addresses and
    // any other user data are NEVER translated — only UI labels go
    // through here. The status-tag labels are NOT here: they live in
    // DisplayStatusLabels and are passed Strings.IsPersian, unchanged.
    public static partial class Strings
    {
        private static readonly Dictionary<string, string> Fa = new Dictionary<string, string>
        {
            { "about_link_source", "کد منبع" },
            { "about_link_telegram", "کانال تلگرام" },
            { "about_link_website", "وب‌سایت" },
            { "about_proxy_note", "آنبار ویندوز دو حالت دارد: VPN (با نصب برای همهٔ کاربران) و پراکسی محلی SOCKS5 و HTTP. نسخهٔ فقط برای یک کاربر یا قابل‌حمل فقط پراکسی است." },
            { "about_tagline", "ساخته‌شده برای قطعی‌های کامل اینترنت، زمانی که DNS تنها راه خروج است." },
            { "about_tag2", "برای کسانی که حاضر نیستند قطع شوند." },
            { "a11y_copy_http", "کپی آدرس پراکسی HTTP" },
            { "a11y_copy_server_link", "کپی لینک سرور {name}" },
            { "a11y_copy_socks", "کپی آدرس پراکسی SOCKS5" },
            { "a11y_copy_ton", "کپی آدرس TON" },
            { "a11y_copy_usdt", "کپی آدرس USDT" },
            { "a11y_copy_value", "کپی {v}" },
            { "a11y_hide_password", "پنهان کردن رمز پراکسی" },
            { "a11y_log_clear", "پاک کردن لاگ" },
            { "a11y_selected", "انتخاب شده" },
            { "a11y_not_selected", "انتخاب نشده" },
            { "a11y_log_copy", "کپی لاگ" },
            { "a11y_log_export", "خروجی گرفتن از لاگ" },
            { "a11y_server_delete", "حذف سرور {name}" },
            { "a11y_server_edit", "ویرایش سرور {name}" },
            { "a11y_server_export", "خروجی گرفتن از سرور {name}" },
            { "a11y_server_test", "تست سرور {name}" },
            { "a11y_show_password", "نمایش رمز پراکسی" },
            { "a11y_sub_delete", "حذف اشتراک" },
            { "a11y_sub_edit", "ویرایش اشتراک" },
            { "a11y_sub_refresh", "تازه‌سازی اشتراک" },
            { "add", "افزودن" },
            { "add_import_s", "لینک unbar:// یا JSON را بچسبانید." },
            { "add_import_t", "ورودی تنظیمات" },
            { "add_server_s", "نام سرور، زون و کلید عمومی را تایپ کنید." },
            { "add_server_t", "افزودن سرور" },
            { "add_sub_s", "لینک اشتراک اضافه کنید تا سرورها به‌روز بمانند." },
            { "add_sub_t", "اشتراک" },
            { "add_title", "افزودن" },
            { "al_support", "پشتیبانی و راهنما" },
            { "auto", "خودکار" },
            { "bw_invalid", "سقف‌های پهنای باند بر حسب KB/s هستند؛ صفر یعنی نامحدود و حداکثر ۱۰۰۰۰۰۰۰ است. مقدار قبلی نگه داشته شد." },
            { "bypass_title", "عبور" },
            { "applies_note", "تغییرات اتصال با اتصال بعدی اعمال می‌شوند." },
            { "autoswitch", "تعویض خودکار" },
            { "back", "بازگشت" },
            { "cancel", "لغو" },
            { "clear", "پاک کردن" },
            { "close", "بستن" },
            { "conn_time", "زمان اتصال" },
            { "connecting", "در حالِ اتصال…" },
            { "copied", "کپی شد" },
            { "copy", "کپی" },
            { "copy_fail", "کپی ناموفق بود: {e}" },
            { "log_clear_fail", "پاک کردن فایل لاگ ناموفق بود: {e}" },
            { "log_cleared", "لاگ پاک شد." },
            { "log_clear_t", "لاگ پاک شود؟" },
            { "log_clear_b", "همهٔ خط‌های لاگ عیب‌یابی حذف می‌شوند و قابل برگشت نیستند. ادامه می‌دهید؟" },
            { "log_export", "خروجی گرفتن" },
            { "log_exported", "لاگ در فایل ذخیره شد." },
            { "log_export_fail", "ذخیرهٔ فایل لاگ ناموفق بود: {e}" },
            { "log_write_fail", "نوشتن فایل لاگ ناموفق بود: {e}" },
            { "creds_note", "نام کاربری و رمز از هر دو پراکسی محافظت می‌کنند. فقط روی همین کامپیوتر ذخیره می‌شوند (DPAPI) و هرگز خالی نمی‌مانند." },
            { "creds_show", "نمایش نام کاربری و رمز" },
            { "copy_all", "کپی همه" },
            { "copy_nothing", "هنوز چیزی برای کپی نیست — وقتی متصل هستید یک اسکن اجرا کنید." },
            { "copied_1", "تعداد {n} ریزالور کپی شد." },
            { "copied_n", "تعداد {n} ریزالور کپی شد." },
            { "core_died_title", "آنبار — هسته متوقف شد" },
            { "core_died_body", "هستهٔ آنبار ناگهان متوقف شد ({reason}).\nپراکسی سیستم بازیابی شد. برای تلاش دوباره «اتصال» را بزنید." },
            { "cred_empty", "نام کاربری و رمز نمی‌توانند خالی باشند؛ مقدار قبلی نگه داشته شد." },
            { "delete", "حذف" },
            { "delete_b_full", "این کار قابل بازگشت نیست. اگر این سرور متصل باشد، اول قطع می‌شود." },
            { "delete_t", "این سرور حذف شود؟" },
            { "donate", "حمایت از آنبار" },
            { "donate_text", "آنبار رایگان و متن‌باز است؛ بدون تبلیغ و بدون اشتراک. هدفش یک چیز است: وقتی اینترنت محدود یا حتی کاملاً قطع می‌شود، از راه DNS راهی برای ارتباط باز بماند. اگر آنبار در روزهای سخت همراهتان بود، حمایت شما هزینهٔ زیرساخت، آزمایش و توسعه را تأمین می‌کند تا این راه برای دیگران هم باز بماند." },
            { "edit", "ویرایش" },
            { "export_note", "رمز پراکسی SOCKS محلی هرگز در خروجی تنظیمات یا کد QR قرار نمی‌گیرد." },
            { "fastest_measuring", "در حال سنجش همهٔ سرورها…" },
            { "fastest_none", "هیچ سروری قابل سنجش نبود." },
            { "fastest_cancelled", "سنجش «سریع‌ترین» لغو شد؛ انتخاب سرور تغییر نکرد." },
            { "fastest_picked", "سریع‌ترین: {name} · {ms} ms" },
            { "f_autostart", "اجرا هنگام ورود به ویندوز" },
            { "f_autostart_note", "روشن که باشد، آنبار هنگام ورود شما به ویندوز اجرا می‌شود. ورودی استارت‌آپ همین‌جا ساخته و حذف می‌شود." },
            { "f_autostart_failed", "نتوانستم ورودی استارت‌آپ ویندوز را تغییر دهم؛ تنظیم بدون تغییر ماند." },
            { "f_bw_down", "دانلود" },
            { "f_bw_sub", "کیلوبایت بر ثانیه · ۰ یعنی نامحدود" },
            { "f_bw_title", "محدودیت پهنای باند" },
            { "f_bw_up", "آپلود" },
            { "f_bypass", "عبور مستقیم ایران (سایت‌ها و IPهای ایران)" },
            { "f_bypass_list", "لیست عبور سفارشی" },
            { "f_bypass_list_sub", "هر دامنه یا IP در یک خط." },
            { "f_bypass_note", "در نصب تازه به‌طور پیش‌فرض روشن است. وقتی روشن باشد، دامنه‌های .ir، بازه‌های IP ایران و فهرست بزرگی از سایت‌های ایرانی خارج از .ir مستقیم وصل می‌شوند و IP واقعی شما برای آن‌ها دیده می‌شود. اگر اتصال مستقیم در ۵ ثانیه ناموفق باشد، به تونل برمی‌گردد." },
            { "f_custom_list", "ریزالورهای سفارشی" },
            { "f_dns_size", "سایز جواب DNS" },
            { "f_dns_note", "خودکار بهترین اندازه را پیدا می‌کند. ۵۱۲ برای شبکهٔ پرخطا و ۱۲۳۲ برای شبکهٔ خوب است." },
            { "auto_value", "خودکار الآن از {v} بایت استفاده می‌کند." },
            { "f_hport", "پورت HTTP" },
            { "f_import_btn", "انتخاب فایل ‎.txt" },
            { "f_lan", "اجازهٔ اتصال از شبکهٔ محلی (LAN)" },
            { "f_lan_auth_off_warn", "هشدار: هر کسی در شبکهٔ محلی شما می‌تواند بدون رمز از پراکسی استفاده کند." },
            { "f_lan_note_off", "خاموش است: در حالت پراکسی فقط همین رایانه می‌تواند از پراکسی استفاده کند؛ در حالت VPN پراکسی محلی اجرا نمی‌شود." },
            { "f_lan_note_on", "روشن است: در حالت پراکسی و VPN، هر دستگاهی در شبکهٔ محلی شما می‌تواند به پراکسی برسد. پراکسی با رمز شما محافظت می‌شود — رمز را قوی و خصوصی نگه دارید. ممکن است ویندوز یک‌بار برای عبور آنبار از دیوار آتش اجازه بخواهد." },
            { "f_lan_reconnect", "از اتصال بعدی اعمال می‌شود." },
            { "f_lan_address", "آی‌پی این رایانه در شبکهٔ محلی" },
            { "f_lan_address_note", "در دستگاه دیگر همین آی‌پی را به‌عنوان نشانی پراکسی وارد کنید." },
            { "f_lan_no_address", "آی‌پی شبکهٔ محلی پیدا نشد؛ اتصال وای‌فای یا کابل شبکه را بررسی کنید." },
            { "f_lang", "Language / زبان" },
            { "f_logs", "لاگ‌های عیب‌یابی" },
            { "f_logs_sub", "لاگ‌های دقیق برای عیب‌یابی. برای صرفه‌جویی در باتری و منابع خاموش کنید." },
            { "f_mtu", "MTU (فقط حالت VPN)" },
            { "f_mtu_note", "اندازهٔ بستهٔ داخلی VPN است. روی خودکار بماند تا با شبکهٔ شما هماهنگ شود." },
            { "f_pass", "رمز (اختیاری، در Windows DPAPI ذخیره می‌شود)" },
            { "f_port", "پورت" },
            { "f_proxy_auth", "رمز عبور لازم باشد" },
            { "f_proxy_auth_off", "خاموش است: پراکسی روی همین رایانه بدون نام کاربری و رمز کار می‌کند. رمزهای ذخیره‌شده برای وقتی که احراز هویت را دوباره روشن کنید نگه داشته می‌شوند." },
            { "f_speed_tray", "نمایش سرعت روی آیکون تری" },
            { "f_speed_tray_sub", "سرعت زندهٔ تونل با نگه‌داشتن نشانگر روی آیکون کنار ساعت ویندوز نشان داده می‌شود." },
            { "f_tcp", "حالت TCP" },
            { "f_tcp_note", "کنار UDP برای هر ریزالور یک مسیر TCP هم اضافه می‌کند." },
            { "f_theme", "پوسته" },
            { "f_update_sub", "فقط بررسی می‌کند و لینک دانلود می‌دهد؛ به‌روزرسانی خودکار ندارد. نسخهٔ فعلی {v} است" },
            { "f_user", "نام کاربری (اختیاری)" },
            { "fastest", "سریع‌ترین" },
            { "fp_fp", "اثر انگشت کلید (SHA-256)" },
            { "fp_name", "نام" },
            { "fp_zone", "زون" },
            { "geo_checking", "در حال بررسی…" },
            { "geo_counts", "{ranges} بازه · {domains} دامنه" },
            { "geo_failed", "به‌روزرسانی فایل‌های جغرافیایی ناموفق بود: {e}" },
            { "geo_latest", "همین نسخهٔ {v} تازه‌ترین است." },
            { "geo_no_folder", "هسته پوشه‌ای برای فایل‌های جغرافیایی ندارد، پس چیزی برای به‌روزرسانی نیست." },
            { "f_geo_note", "فهرست‌ها داخل برنامه نیستند تا برنامه کوچک بماند: با اتصال از راه تونل دانلود می‌شوند، روزی یک بار خودشان تازه می‌شوند و با همین دکمه هم به‌روز می‌شوند." },
            { "geo_update_btn", "به‌روزرسانی" },
            { "geo_updated", "آخرین به‌روزرسانی" },
            { "geo_updated_new", "فایل‌های جغرافیایی به نسخهٔ {v} به‌روز شدند ({ranges} بازه، {domains} دامنه)." },
            { "geo_ver", "نسخهٔ فهرست‌ها" },
            { "geo_intro", "عبور مستقیم ایران و فایل‌های جغرافیایی (۱٫۰٫۶)" },
            { "geo_lists", "فهرست‌های جغرافیایی" },
            { "geo_not_downloaded", "هنوز دانلود نشده" },
            { "healthy", "سالم" },
            { "help_no_results", "چیزی با این عبارت پیدا نشد؛ کلمهٔ دیگری امتحان کنید یا موضوع‌های زیر را مرور کنید." },
            { "help_search_ph", "جستجو در راهنما…" },
            { "help_sub", "از اضافه‌کردن سرور تا عیب‌یابی اتصال — قدم‌به‌قدم و به زبان ساده." },
            { "help_support_b", "راهنمای کامل روی وب‌سایت آنبار است و خبرها و راهنماهای تازه در کانال تلگرام منتشر می‌شود." },
            { "help_support_t", "هنوز سؤال یا مشکلی دارید؟" },
            { "help_title", "راهنما" },
            { "hist_cleared", "سابقه پاک شد." },
            { "hist_empty", "هنوز نشستی ثبت نشده است. یک بار وصل شوید تا نشست اینجا نمایش داده شود." },
            { "hist_title", "سابقهٔ اتصال" },
            { "hist_clear", "پاک کردن سابقه" },
            { "hist_clear_t", "سابقه حذف شود؟" },
            { "hist_clear_b", "همهٔ سابقهٔ اتصال حذف می‌شود و قابل برگشت نیست. ادامه می‌دهید؟" },
            { "import_confirm_t", "این سرور اضافه شود؟" },
            { "import_err", "ورودی معتبر نیست؛ یک لینک unbar://‎ یا کانفیگ JSON با فیلدهای zone و pubkey (کلید عمومی Base64) بچسبانید." },
            { "import_empty", "در آن فایل نشانی معتبر ریزالوری پیدا نشد." },
            { "import_invalid", " ({n} خط نامعتبر نادیده گرفته شد)" },
            { "edit_zone_invalid", "zone یک نام میزبان معتبر نیست (مثل r.example.net)." },
            { "edit_pubkey_invalid", "کلید عمومی باید Base64 استاندارد و دقیقاً ۳۲ بایتی باشد." },
            { "edit_duplicate", "سروری با همین zone و کلید از قبل هست." },
            { "edit_server", "ویرایش" },
            { "import_fail", "وارد کردن ناموفق بود: {e}" },
            { "import_note", "لینک unbar://‎ یا کانفیگ JSON را بچسبانید. لینک همین‌جا تجزیه می‌شود و هرگز ذخیره یا ثبت نمی‌شود." },
            { "latency", "تأخیر" },
            { "latency_test_all", "تست همه" },
            { "logs_intro", "لاگ عیب‌یابی برنامه با زمان و سطح هر خط. وقتی لاگ‌گیری روشن است در unbar.log نگه داشته می‌شود و اندازه‌اش محدود می‌ماند؛ می‌توانید کپی یا در فایل ذخیره‌اش کنید." },
            { "logs_off_note", "لاگ‌گیری خاموش است. از تنظیمات روشنش کنید تا فایل لاگ نگه داشته شود. خط‌های همین نشست هنوز پایین نشان داده می‌شوند." },
            { "nav_about", "درباره" },
            { "nav_help", "راهنما" },
            { "nav_home", "خانه" },
            { "nav_servers", "سرورها" },
            { "nav_settings", "تنظیمات" },
            { "nettest", "تست شبکه" },
            { "no_server", "هیچ سروری پیکربندی نشده است." },
            { "nt_canceled", "قبل از پایان متوقف شد." },
            { "nt_core_old", "هسته نقطهٔ پایانی تست شبکه را ندارد؛ به‌جای آن بررسی‌های داخلی اجرا شدند." },
            { "nt_forget", "فراموش کن" },
            { "nt_note_count", "{n} از {m} ریزالور جواب دادند." },
            { "nt_note_none", "هیچ‌کدام جواب ندادند." },
            { "nt_report", "اشتراک‌گذاری گزارش" },
            { "nt_run", "شروع تست" },
            { "nt_intro", "بررسی می‌کند روی این شبکه چه چیزی رد می‌شود: DNS معمولی، رسیدن DNS به سرور شما، و یک دست‌دهی واقعی تونل. چیزی را تغییر نمی‌دهد و در حالت وصل و قطع کار می‌کند." },
            { "nt_report_note", "گزارش فقط آدرس ریزالورها را دارد، هیچ‌وقت آدرس یا کلید سرور شما را نه." },
            { "nt_sub", "بررسی می‌کند تونل DNS روی این شبکه رد می‌شود یا نه و بهترین تنظیماتش را پیشنهاد می‌دهد." },
            { "nt_title", "تست شبکه" },
            { "nt_running", "در حال تست…" },
            { "nt_s1", "DNS ساده" },
            { "nt_s2", "رسیدن به سرور روی UDP" },
            { "nt_s3", "رسیدن به سرور روی TCP" },
            { "nt_s4", "دست‌دادن واقعی تونل" },
            { "nt_step_running", "در حال تست…" },
            { "nt_suggest", "پیشنهاد برای این شبکه: TCP {tcp}، اندازهٔ پاسخ {size}" },
            { "nt_use", "استفاده برای این شبکه" },
            { "nt_verdict_blocked", "DNS اینجا کار می‌کند، ولی به سرور شما نمی‌رسد." },
            { "nt_verdict_dns", "DNS روی این شبکه بسته است." },
            { "nt_verdict_noserver", "برای تست تونل یک سرور انتخاب کنید. فقط DNS معمولی بررسی شد." },
            { "nt_verdict_tcp", "تونل اینجا فقط از طریق TCP کار می‌کند." },
            { "port_invalid", "پورت معتبر نیست (۱ تا ۶۵۵۳۵)؛ مقدار قبلی نگه داشته شد." },
            { "psiphon_title", "سایفون" },
            { "psiphon_subtitle", "خروجی از کشور دیگر، از داخل تونل آنبار." },
            { "psiphon_exit_country", "کشور خروجی" },
            { "psiphon_auto", "سریع‌ترین" },
            { "psiphon_regions_empty", "لیست کشورها بعد از اولین اتصال با سایفون روشن می‌رسد." },
            { "psiphon_status_connecting", "در حال اتصال به سایفون: {c}…" },
            { "psiphon_status_connected", "به سایفون وصل است ({c})." },
            { "psiphon_status_stopped", "سایفون هنوز وصل نشده است." },
            { "psiphon_status_retrying", "سایفون هنوز وصل نشده — در حال تلاش دوباره…" },
            { "psiphon_status_failed", "اتصال سایفون ناموفق بود — همچنان در حال تلاش…" },
            { "psiphon_status_unavailable", "فعلاً هیچ سرور سایفونِ در دسترسی در {c} نیست — همچنان در حال تلاش. می‌توانید کشور دیگری انتخاب کنید." },
            { "psiphon_show_on_home", "نمایش در صفحهٔ اصلی" },
            { "proxy_card", "پراکسی محلی" },
            { "proxy_pass", "رمز پراکسی" },
            { "pubkey_lbl", "کلید عمومی سرور (Base64 Ed25519)" },
            { "proxy_running", "پراکسی در حال اجراست" },
            { "proxy_stopped", "پراکسی متوقف است" },
            { "proxy_user", "نام کاربری پراکسی" },
            { "qs1_b", "از صفحهٔ «سرورها» سرور را دستی اضافه کنید، یا لینک کانفیگ (unbar://‎)، کانفیگ JSON یا اشتراک را وارد کنید؛ در ویندوز اسکن QR برای افزودن سرور نیست. آنبار سرور آماده ندارد؛ سرور خودتان را می‌خواهد." },
            { "qs1_t", "سرورتان را اضافه کنید" },
            { "qs2_b_proxy", "در نوار کناری حالت «پراکسی» (نارنجی) انتخاب شده است. در صفحهٔ «خانه» سرور را انتخاب و دکمهٔ «اتصال» را بزنید؛ برچسب‌ها که «محافظت‌شده» و «پراکسی آماده» شدند، تونل و پراکسی محلی برقرارند." },
            { "qs2_b_vpn", "در نوار کناری حالت VPN (آبی) انتخاب شده است. در صفحهٔ «خانه» سرور را انتخاب و دکمهٔ «اتصال» را بزنید؛ برچسب که «محافظت‌شده» شد، کل رایانه از تونل می‌گذرد." },
            { "qs2_t", "متصل شوید" },
            { "qs3_b_proxy", "نشانی SOCKS5 را در مرورگر یا برنامهٔ مقصد وارد کنید تا ترافیکش از تونل بگذرد، یا بگذارید پراکسی سیستمی ویندوز که با اتصال تنظیم شده برنامه‌های پیرو آن را پوشش دهد. برنامه‌ای که پراکسی را نادیده بگیرد مستقیم وصل می‌شود." },
            { "qs3_b_vpn", "در حالت VPN چیزی برای تنظیم در برنامه‌ها نیست؛ همهٔ برنامه‌ها از تونل می‌گذرند. برای اطمینان، برچسب کشور و IP روی کارت وضعیت خانه را ببینید." },
            { "qs3_t_proxy", "پراکسی را در برنامه‌ها تنظیم کنید" },
            { "qs3_t_vpn", "همهٔ برنامه‌ها پوشش داده می‌شوند" },
            { "qs_copy_proxy", "کپی نشانی پراکسی" },
            { "qs_go_home", "رفتن به خانه" },
            { "qs_title", "شروع سریع — سه قدم تا اتصال" },
            { "quality", "کیفیت اتصال" },
            { "res_builtin", "داخلی" },
            { "res_custom_hint", "ریزالورها را با هر فرمتی تایپ کنید، برنامه خودش آن‌ها را استاندارد می‌کند (:53 اضافه می‌کند، فاصله‌ها و نمادهای اضافی را حذف می‌کند) و به‌صورت خودکار ذخیره می‌کند. بازه‌های CIDR هم پشتیبانی می‌شوند — مثلاً 0.0.0.0/24 کل بازه را اسکن می‌کند." },
            { "res_mode_builtin", "از لیست داخلی ریزالورهای ایرانی و پابلیک استفاده می‌شود." },
            { "res_custom", "سفارشی" },
            { "resolvers_title", "ریزالورها" },
            { "res_import", "وارد کردن" },
            { "resolvers_active", "ریزالورهای فعال" },
            { "save", "ذخیره" },
            { "scan_btn", "اسکن" },
            { "show", "نمایش" },
            { "hide", "پنهان" },
            { "servers_empty_b", "آنبار بدون هیچ سرور پیش‌فرضی عرضه می‌شود. برای اتصال، سرور خودتان (زون و کلید عمومی Ed25519) را اضافه کنید." },
            { "servers_empty_add", "افزودن سرور" },
            { "servers_empty_t", "هیچ سروری اضافه نشده است" },
            { "scan_btn_long", "اسکن ریزالورها" },
            { "scan_scanning", "در حال اسکن…" },
            { "scan_finished", "اسکن تمام شد: {r} پاسخ‌دهنده، {v} تأییدشده با Soar." },
            { "scan_no_server", "اول یک سرور اضافه و انتخاب کنید — اسکن ریزالورها را با کانفیگ سرور انتخاب‌شده تأیید می‌کند." },
            { "scan_start_fail", "اسکن شروع نشد. برای جزئیات به لاگ نگاه کنید." },
            { "scan_stopped", "اسکن متوقف شد — نتایج پیداشده تا اینجا نگه داشته شد." },
            { "scan_s1", "پیدا کردن ریزالورهایی که جواب می‌دهند" },
            { "scan_s2", "بررسی رسیدن به سرور شما" },
            { "scan_s3", "رتبه‌بندی و ذخیرهٔ بهترین‌ها" },
            { "scan_stop", "توقف" },
            { "server_name", "نام سرور" },
            { "zone_lbl", "زون (مثلاً t.example.com)" },
            { "session_total", "مجموع نشست" },
            { "set_appearance", "ظاهر و زبان" },
            { "set_conn", "اتصال" },
            { "set_logs", "سیستم و عیب‌یابی" },
            { "settings_no_results", "چیزی با این عبارت در تنظیمات پیدا نشد." },
            { "settings_search_clear", "پاک کردن جستجوی تنظیمات" },
            { "settings_search_ph", "جستجو در تنظیمات…" },
            { "set_proxy", "پراکسی SOCKS محلی" },
            { "set_resolvers", "ریزالورها" },
            { "set_routing", "مسیریابی" },
            { "sp_down", "دانلود" },
            { "sp_up", "آپلود" },
            { "st_responding", "پاسخ‌دهنده: {n}" },
            { "st_saved", "ذخیره‌شده: {n}" },
            { "st_scanned", "اسکن‌شده: {x} از {y}" },
            { "st_verified", "تأییدشده: {n}" },
            { "state_collapsed", "بسته شده" },
            { "state_expanded", "باز شده" },
            { "status_disconn", "در حال قطع اتصال…" },
            { "streams", "استریم‌ها" },
            { "sub_auto", "به‌روزرسانی خودکار هنگام باز شدن برنامه" },
            { "sub_badge", "اشتراک" },
            { "sub_delete_b", "این اشتراک و {n} سرور آن حذف می‌شوند. سرورهای دستی شما دست نمی‌خورند." },
            { "sub_delete_t", "این اشتراک حذف شود؟" },
            { "sub_duplicate_url", "این لینک اشتراک قبلاً اضافه شده است." },
            { "sub_https", "فقط لینک‌های HTTPS پذیرفته می‌شوند." },
            { "sub_never", "هرگز به‌روزرسانی نشده" },
            { "sub_paste", "چسباندن" },
            { "sub_title", "اشتراک" },
            { "sub_count_1", "به‌روزرسانی شد · {n} سرور" },
            { "sub_count_n", "به‌روزرسانی شد · {n} سرور" },
            { "sub_failed", "به‌روزرسانی اشتراک ناموفق بود: {e}" },
            { "sub_err_new", "لینک اشتراک معتبر نیست؛ فقط لینک HTTPS پذیرفته می‌شود." },
            { "sub_refresh", "تازه‌سازی" },
            { "sub_refreshed_msg", "به‌روزرسانی شد · {a} سرور از اشتراک." },
            { "sub_refreshed_skipped_msg", "به‌روزرسانی شد · {a} سرور، {s} مورد رد شد." },
            { "sub_fetch", "وقتی وصل هستید فهرست اول از راه تونل گرفته می‌شود و وقتی قطع هستید مستقیم از راه HTTPS." },
            { "sub_updated_at", "آخرین به‌روزرسانی: {d}" },
            { "sub_updating", "در حال به‌روزرسانی…" },
            { "sub_url", "لینک اشتراک" },
            { "sysproxy_restore", "بازگردانی پراکسی سیستمی" },
            { "sysproxy_set", "تنظیم پراکسی سیستمی" },
            { "test", "تست" },
            { "test_all_done", "تست تأخیر تمام شد." },
            { "test_all_running", "در حال تست همهٔ سرورها…" },
            { "test_result", "{name}: {ms} ms." },
            { "test_unreachable", "{name}: در دسترس نیست." },
                        { "share_qr_title", "QR اتصال دستگاه" },
            { "share_qr_telegram", "تلگرام" },
            { "share_qr_socks", "SOCKS5" },
            { "share_qr_manual", "دستی" },
            { "share_qr_socks_note", "این کد را با برنامهٔ پراکسی دستگاه دیگر اسکن کنید؛ دستگاه باید روی همان وای‌فای باشد." },
            { "share_manual_type", "نوع پراکسی" },
            { "share_manual_server", "سرور" },
            { "share_port", "پورت" },
            { "share_username", "نام کاربری" },
            { "share_password", "رمز" },
            { "share_manual_note", "همین مقادیر را در مرورگر یا یک اپ پراکسی وارد کنید." },
            { "share_qr_button", "QR اتصال دستگاه" },
            { "share_qr_disconnected", "آنبار وصل نیست؛ این کد بعد از اتصال کار می‌کند." },
            { "tgproxy_set", "تنظیم پراکسی تلگرام" },
            { "tgproxy_save_first", "نام کاربری یا رمز پراکسی تغییر کرده ولی ذخیره نشده است. اول «ذخیره» را بزنید، بعد دوباره تلاش کنید." },
            { "tgproxy_qr_note", "برای افزودن همین پراکسی در گوشی، این کد را با دوربین گوشی اسکن کنید؛ گوشی باید روی همان وای‌فای باشد." },
            { "theme_dark", "تیره" },
            { "theme_high_contrast", "کنتراست بالا" },
            { "theme_light", "روشن" },
            { "theme_system", "سیستم" },
            { "toast_copied", "در کلیپ‌بورد کپی شد." },
            { "toast_no_server", "اول یک سرور اضافه کنید." },
            { "toast_restart", "تغییرات از اتصال بعدی اعمال می‌شوند" },
            { "toast_saved", "ذخیره شد." },
            { "save_fail", "ذخیره ناموفق بود: {e}" },
            { "upd_fail", "بررسی به‌روزرسانی ناموفق بود: {e}" },
            { "paste_fail", "خواندن کلیپ‌بورد ناموفق بود: {e}" },
            { "paste_empty", "کلیپ‌بورد متن ندارد." },
            { "link_open_fail", "باز کردن لینک ناموفق بود." },
            { "sysproxy_fail", "تنظیم پراکسی سیستم ناموفق بود." },
            { "sysproxy_next", "پراکسی سیستم هنگام اتصال بعدی اعمال می‌شود." },
            { "scan_ctrl_fail", "هسته درخواست اسکن را نپذیرفت؛ وضعیت اسکن عوض نشد." },
            { "nettest_cancel_fail", "لغو تست شبکه ناموفق بود؛ تست هنوز در حال اجراست." },
            { "fastest_no_server", "برای سریع‌ترین اول یک سرور اضافه کنید." },
            { "test_all_fail", "تست همهٔ سرورها کامل نشد." },
            { "server_busy", "هنگام اتصال یا تعویض حالت، این کار ممکن نیست." },
            { "edit_connected_note", "این سرور متصل است؛ تغییر از اتصال بعدی اعمال می‌شود." },
            { "sub_server_note", "این سرور از اشتراک آمده است؛ به‌روزرسانی اشتراک آن را بازنویسی می‌کند." },
            { "lang_system", "سیستم" },
            { "ports_equal", "پورت SOCKS و HTTP نمی‌توانند یکی باشند." },
            { "resolver_invalid_n", "تعداد {n} نشانی نامعتبر حذف شد." },
            { "toast_scan_done", "اسکن کامل شد." },
            { "toast_scan_stopped", "اسکن متوقف شد؛ نتایج تا اینجا نگه داشته شد" },
            { "toast_server_added", "سرور اضافه شد." },
            { "toast_server_deleted", "سرور حذف شد." },
            { "toast_sub_updated", "اشتراک به‌روز شد." },
            { "topics_title", "موضوع‌های راهنما" },
            { "tray_connected", "وصل است" },
            { "tray_connect", "اتصال" },
            { "tray_disconnect", "قطع اتصال" },
            { "tray_exit", "خروج" },
            { "tray_show", "نمایش پنجره" },
            { "upd_check", "بررسی به‌روزرسانی" },
            { "upd_checking", "در حال بررسی به‌روزرسانی…" },
            { "upd_latest", "شما تازه‌ترین نسخه را دارید ({v})." },
            { "upd_new", "نسخهٔ تازه‌تری موجود است: {v}." },
            { "upd_title", "به‌روزرسانی" },
            { "upd_open", "باز کردن صفحهٔ انتشار" },
            { "usage_month", "مصرف این ماه" },
            { "usage_today", "مصرف امروز" },
            { "connection_mode", "حالت اتصال" },
            { "mode_vpn", "VPN" },
            { "mode_proxy", "پراکسی" },
            { "vpn_unavailable", "حالت VPN به نصب برای همهٔ کاربران نیاز دارد؛ در این نسخهٔ فقط برای یک کاربر یا قابل‌حمل در دسترس نیست. حالت پراکسی همچنان کار می‌کند." },
            { "vpn_service_failed", "سرویس VPN شروع نشد. اتصال برقرار نشد و ترافیک مستقیم آزاد نشد." },
            { "vpn_hold_title", "ترافیک بسته است (kill switch)" },
            { "vpn_hold_body", "Kill switch ترافیک مستقیم را بسته نگه داشته است. دوباره تلاش کنید یا آن را صریحاً آزاد کنید." },
            { "vpn_release", "آزاد کردن" },
            { "vpn_retry", "تلاش دوباره" },
            { "vpn_released", "Kill switch آزاد شد." },
            { "vpn_release_failed", "آزاد کردن kill switch ناموفق بود؛ ترافیک همچنان بسته است." },
            { "vpn_blocked_retry", "اتصال VPN قطع شد و kill switch ترافیک را بسته نگه داشته است. دوباره تلاش کنید یا آن را آزاد کنید." },
            { "set_vpn", "محافظت" },
            { "f_kill_switch", "قطع اینترنت هنگام قطع VPN (Kill switch)" },
            { "f_kill_switch_note", "اگر اتصال قطع شود، همهٔ ترافیک مسدود می‌شود." },
            { "f_lan_direct", "شبکهٔ محلی مستقیم" },
            { "f_lan_direct_note", "چاپگر، اشتراک فایل و دستگاه‌های دیگر شبکهٔ محلی بیرون از تونل در دسترس می‌مانند. فقط وقتی kill switch روشن است اثر دارد." },
            { "vpn_settings_note", "حالت VPN به سرویس محدود VPN آنبار نیاز دارد که با نصب برای همهٔ کاربران ثبت می‌شود. نسخهٔ فقط برای یک کاربر یا قابل‌حمل فقط پراکسی است." },
            { "vpn_next_connect", "از اتصال VPN بعدی اعمال می‌شود." },
            { "bypass_invalid", "فهرست عبور نامعتبر است: هر مورد باید دامنه (با نقطه)، IP یا CIDR باشد؛ حداکثر ۵۱۲ مورد. چیزی ذخیره نشد." },
            { "manual_server", "سرور" },
            { "manual_name_optional", "نام سرور" },
            { "manual_zone", "زون (مثلاً t.example.com)" },
            { "manual_pubkey", "کلید عمومی سرور (Base64 Ed25519)" },
            { "manual_test", "تست اتصال" },
            { "manual_testing", "در حال تست…" },
            { "manual_test_ok", "سرور پاسخ داد: {ms} ms. می‌توانید آن را اضافه کنید." },
            { "manual_test_fail", "سرور در تست پاسخ نداد. باز هم می‌توانید آن را اضافه کنید." },
            { "home_vpn_title", "VPN" },
            { "home_vpn_running", "در حال اجرا" },
            { "home_vpn_stopped", "متوقف است" },
            { "home_vpn_note", "در حالت VPN ترافیک رایانه از تونل می‌گذرد و پراکسی سیستمی خاموش است. برای استفادهٔ دستگاه‌های دیگر، «اشتراک اتصال (LAN)» را در تنظیمات روشن کنید." },
            { "home_vpn_lan_note", "اشتراک اتصال (LAN) روشن است: دستگاه‌های شبکهٔ محلی می‌توانند از پراکسی زیر استفاده کنند؛ ترافیک همین رایانه از VPN می‌گذرد و پراکسی سیستمی خاموش می‌ماند." },
            { "connect_failed", "اتصال ناموفق بود. برای جزئیات به لاگ نگاه کنید." },
            { "vpn_core_died_hold", "هستهٔ آنبار ناگهان متوقف شد و kill switch ترافیک را بسته نگه داشته است. از نوار کناری دوباره تلاش کنید یا kill switch را آزاد کنید." },
        };

        private static readonly Dictionary<string, string> En = new Dictionary<string, string>
        {
            { "about_link_source", "Source code" },
            { "about_link_telegram", "Telegram channel" },
            { "about_link_website", "Website" },
            { "about_proxy_note", "Windows Unbar has two modes: VPN (with the all-users installation) and a local SOCKS5 + HTTP proxy. A per-user or portable copy is Proxy-only." },
            { "about_tagline", "Built for total blackouts, when DNS is the only way out." },
            { "about_tag2", "For people who refuse to be cut off." },
            { "a11y_copy_http", "Copy HTTP proxy address" },
            { "a11y_copy_server_link", "Copy link for server {name}" },
            { "a11y_copy_socks", "Copy SOCKS5 proxy address" },
            { "a11y_copy_ton", "Copy TON address" },
            { "a11y_copy_usdt", "Copy USDT address" },
            { "a11y_copy_value", "Copy {v}" },
            { "a11y_hide_password", "Hide proxy password" },
            { "a11y_log_clear", "Clear log" },
            { "a11y_selected", "Selected" },
            { "a11y_not_selected", "Not selected" },
            { "a11y_log_copy", "Copy log" },
            { "a11y_log_export", "Export log" },
            { "a11y_server_delete", "Delete server {name}" },
            { "a11y_server_edit", "Edit server {name}" },
            { "a11y_server_export", "Export server {name}" },
            { "a11y_server_test", "Test server {name}" },
            { "a11y_show_password", "Show proxy password" },
            { "a11y_sub_delete", "Delete subscription" },
            { "a11y_sub_edit", "Edit subscription" },
            { "a11y_sub_refresh", "Refresh subscription" },
            { "add", "Add" },
            { "add_import_s", "Paste an unbar:// link or JSON." },
            { "add_import_t", "Import config" },
            { "add_server_s", "Type the server name, zone and public key." },
            { "add_server_t", "Add server" },
            { "add_sub_s", "Add a subscription link to keep servers up to date." },
            { "add_sub_t", "Subscription" },
            { "add_title", "Add" },
            { "al_support", "Support & guides" },
            { "auto", "Auto" },
            { "applies_note", "Connection changes apply on the next connection." },
            { "bw_invalid", "Bandwidth caps are KB/s, 0 = unlimited, at most 10000000. The previous value was kept." },
            { "bypass_title", "Bypass" },
            { "autoswitch", "Auto switch" },
            { "back", "Back" },
            { "cancel", "Cancel" },
            { "clear", "Clear" },
            { "close", "Close" },
            { "conn_time", "Connection time" },
            { "connecting", "Connecting…" },
            { "copied", "Copied" },
            { "copy", "Copy" },
            { "copy_fail", "Could not copy: {e}" },
            { "log_clear_fail", "Could not clear the log file: {e}" },
            { "log_cleared", "Log cleared." },
            { "log_clear_t", "Clear the log?" },
            { "log_clear_b", "All diagnostic log lines will be deleted and cannot be recovered. Continue?" },
            { "log_export", "Export" },
            { "log_exported", "Log saved to file." },
            { "log_export_fail", "Could not save the log file: {e}" },
            { "log_write_fail", "Could not write the log file: {e}" },
            { "creds_note", "The username and password protect both proxies. They are stored on this PC only (DPAPI) and are never empty." },
            { "creds_show", "Show username & password" },
            { "copy_all", "Copy all" },
            { "copy_nothing", "Nothing to copy yet — run a scan while connected." },
            { "copied_1", "Copied {n} resolver." },
            { "copied_n", "Copied {n} resolvers." },
            { "core_died_title", "Unbar — core stopped" },
            { "core_died_body", "The Unbar core stopped unexpectedly ({reason}).\nThe system proxy was restored. Press Connect to try again." },
            { "cred_empty", "Username and password can't be empty; the previous values were kept." },
            { "delete", "Delete" },
            { "delete_b_full", "This cannot be undone. If this is the connected server, it is disconnected first." },
            { "delete_t", "Delete server?" },
            { "donate", "Support Unbar" },
            { "donate_text", "Unbar is free and open source, with no ads and no subscriptions. It exists for one reason: to keep a line open over DNS when the internet is filtered, or shut down entirely. If Unbar stood by you on a hard day, your support covers the infrastructure, testing and development that keep that line open for the next person." },
            { "edit", "Edit" },
            { "export_note", "Local SOCKS credentials are never included in exported configs or QR codes." },
            { "fastest_measuring", "Measuring all servers…" },
            { "fastest_none", "No server could be measured." },
            { "fastest_cancelled", "Fastest measurement cancelled; your server selection did not change." },
            { "fastest_picked", "Fastest: {name} · {ms} ms" },
            { "f_autostart", "Run when I sign in to Windows" },
            { "f_autostart_note", "When on, Unbar starts when you sign in to Windows. The startup entry is created and removed here." },
            { "f_autostart_failed", "Could not change the Windows startup entry; the setting was left unchanged." },
            { "f_bw_down", "Download" },
            { "f_bw_sub", "KB/s · 0 = unlimited" },
            { "f_bw_title", "Bandwidth limit" },
            { "f_bw_up", "Upload" },
            { "f_bypass", "Iran geo bypass (Iranian sites & IPs)" },
            { "f_bypass_list", "Custom bypass list" },
            { "f_bypass_list_sub", "One domain or IP per line." },
            { "f_bypass_note", "On by default on a new install. When on, .ir domains, Iranian IP ranges and a large list of Iranian sites outside .ir connect directly and your real IP is visible to them. If the direct connection fails within 5 seconds, it falls back to the tunnel." },
            { "f_custom_list", "Custom resolvers" },
            { "f_dns_size", "DNS answer size" },
            { "f_dns_note", "Auto finds the best size. Use 512 on a lossy network and 1232 on a good one." },
            { "auto_value", "Auto is using {v} bytes now." },
            { "f_hport", "HTTP port" },
            { "f_import_btn", "Choose a .txt file" },
            { "f_lan", "Allow connections from the local network (LAN)" },
            { "f_lan_auth_off_warn", "Warning: anyone on your local network can use the proxy without a password." },
            { "f_lan_note_off", "Off: in Proxy mode only this computer can use the proxy; in VPN mode the local proxy does not run." },
            { "f_lan_note_on", "On: in Proxy mode and VPN mode, every device on your local network can reach the proxy. It is protected by your proxy password — keep the password strong and private. Windows may ask once to allow Unbar through the firewall." },
            { "f_lan_reconnect", "Applies on the next connect." },
            { "f_lan_address", "This computer's IP on the local network" },
            { "f_lan_address_note", "Enter this IP as the proxy host on the other device." },
            { "f_lan_no_address", "No local-network IP found; check the Wi-Fi or Ethernet connection." },
            { "f_lang", "Language / زبان" },
            { "f_logs", "Diagnostic logs" },
            { "f_logs_sub", "Detailed logs for troubleshooting. Turn off to save battery and resources." },
            { "f_mtu", "MTU (VPN mode only)" },
            { "f_mtu_note", "Inner VPN packet size. Keep Auto to match your network." },
            { "f_pass", "Password (optional, stored in Windows DPAPI)" },
            { "f_port", "Port" },
            { "f_proxy_auth", "Require password" },
            { "f_proxy_auth_off", "Off: the proxy works without a username or password on this computer. Your saved credentials are kept for when you turn authentication back on." },
            { "f_speed_tray", "Show speed on the tray icon" },
            { "f_speed_tray_sub", "The live tunnel speed is shown when you hover the icon next to the Windows clock." },
            { "f_tcp", "TCP Mode" },
            { "f_tcp_note", "Adds a TCP path next to UDP for every resolver." },
            { "f_theme", "Theme" },
            { "f_update_sub", "Check-only, with a download link; there is no automatic update. Current version is {v}" },
            { "f_user", "Username (optional)" },
            { "fastest", "Fastest" },
            { "fp_fp", "Key fingerprint (SHA-256)" },
            { "fp_name", "Name" },
            { "fp_zone", "Zone" },
            { "geo_checking", "Checking…" },
            { "geo_counts", "{ranges} ranges · {domains} domains" },
            { "geo_failed", "Geo update failed: {e}" },
            { "geo_latest", "Already the latest version ({v})." },
            { "geo_no_folder", "The core has no geo folder set, so there is nothing to update." },
            { "f_geo_note", "The lists are not bundled, so the app stays small: they download through the tunnel when you connect, refresh by themselves once a day, and update with this button too." },
            { "geo_update_btn", "Update geo files" },
            { "geo_updated", "Last updated" },
            { "geo_updated_new", "Geo files updated to {v} ({ranges} ranges, {domains} domains)." },
            { "geo_ver", "Geo lists version" },
            { "geo_intro", "Iran geo bypass & the geo files (1.0.6)" },
            { "geo_lists", "Geo lists" },
            { "geo_not_downloaded", "Not downloaded yet" },
            { "healthy", "Healthy" },
            { "help_no_results", "Nothing matches that search; try different words or browse the topics below." },
            { "help_search_ph", "Search the guide…" },
            { "help_sub", "From adding a server to fixing a connection — step by step, in plain language." },
            { "help_support_b", "The full guide lives on the Unbar website, and news and fresh guides are posted on the Telegram channel." },
            { "help_support_t", "Still have a question or a problem?" },
            { "help_title", "Guide" },
            { "hist_cleared", "History cleared." },
            { "hist_empty", "No sessions yet. Connect once and the session will appear here." },
            { "hist_title", "Connection history" },
            { "hist_clear", "Clear history" },
            { "hist_clear_t", "Delete history?" },
            { "hist_clear_b", "All connection history will be deleted and cannot be recovered. Continue?" },
            { "import_confirm_t", "Add this server?" },
            { "import_err", "Invalid input — paste an unbar:// link or a JSON config with zone and pubkey fields (Base64 public key)." },
            { "import_empty", "No valid resolver addresses found in that file." },
            { "import_invalid", " ({n} invalid lines ignored)" },
            { "edit_zone_invalid", "Zone is not a valid hostname (e.g. r.example.net)." },
            { "edit_pubkey_invalid", "Public key must be canonical Base64 of exactly 32 bytes." },
            { "edit_duplicate", "A server with this zone and key already exists." },
            { "edit_server", "Edit" },
            { "import_fail", "Could not import: {e}" },
            { "import_note", "Paste an unbar:// link or a JSON config. The link is parsed here and never stored or logged." },
            { "latency", "Latency" },
            { "latency_test_all", "Test all" },
            { "logs_intro", "The app diagnostic log, with a timestamp and level on every line. While logging is on it is kept in unbar.log and stays size-bounded; you can copy it or save it to a file." },
            { "logs_off_note", "Logging is off. Turn it on in Settings to keep a log file. Lines from this session are still shown below." },
            { "nav_about", "About" },
            { "nav_help", "Guide" },
            { "nav_home", "Home" },
            { "nav_servers", "Servers" },
            { "nav_settings", "Settings" },
            { "nettest", "Network test" },
            { "no_server", "No server configured." },
            { "nt_canceled", "Stopped before the end." },
            { "nt_core_old", "The core does not have the network-test endpoint, so the built-in checks ran instead." },
            { "nt_forget", "Forget" },
            { "nt_note_count", "{n} of {m} resolvers answered." },
            { "nt_note_none", "None answered." },
            { "nt_report", "Share report" },
            { "nt_run", "Start test" },
            { "nt_intro", "Checks what gets through on this network: plain DNS, DNS reaching your server, and a real tunnel handshake. It changes nothing and works connected or not." },
            { "nt_report_note", "The report lists resolver addresses only, never your server's address or key." },
            { "nt_sub", "Checks whether the DNS tunnel can get through on this network and suggests the best settings for it." },
            { "nt_title", "Network test" },
            { "nt_running", "Testing…" },
            { "nt_s1", "Plain DNS" },
            { "nt_s2", "Reaching your server over UDP" },
            { "nt_s3", "Reaching your server over TCP" },
            { "nt_s4", "A real tunnel handshake" },
            { "nt_step_running", "Testing…" },
            { "nt_suggest", "Suggested for this network: TCP {tcp}, answer size {size}" },
            { "nt_use", "Use for this network" },
            { "nt_verdict_blocked", "DNS works here, but it does not reach your server." },
            { "nt_verdict_dns", "DNS is blocked on this network." },
            { "nt_verdict_noserver", "Select a server to test the tunnel. Only plain DNS was checked." },
            { "nt_verdict_tcp", "The tunnel works here only over TCP." },
            { "port_invalid", "Invalid port (1–65535); the previous value was kept." },
            { "psiphon_title", "Psiphon" },
            { "psiphon_subtitle", "Exit from another country, inside the Unbar tunnel." },
            { "psiphon_exit_country", "Exit country" },
            { "psiphon_auto", "Fastest" },
            { "psiphon_regions_empty", "The country list arrives after the first connection with Psiphon on." },
            { "psiphon_status_connecting", "Connecting to Psiphon: {c}…" },
            { "psiphon_status_connected", "Connected to Psiphon ({c})." },
            { "psiphon_status_stopped", "Psiphon is not connected yet." },
            { "psiphon_status_retrying", "Psiphon couldn't connect yet — retrying…" },
            { "psiphon_status_failed", "Psiphon connection failed — still retrying…" },
            { "psiphon_status_unavailable", "No reachable Psiphon servers in {c} right now — still trying. You can choose another country." },
            { "psiphon_show_on_home", "Show on Home" },
            { "proxy_card", "Local proxy" },
            { "proxy_pass", "Proxy password" },
            { "pubkey_lbl", "Server public key (Base64 Ed25519)" },
            { "proxy_running", "Proxy is running" },
            { "proxy_stopped", "Proxy is stopped" },
            { "proxy_user", "Proxy username" },
            { "qs1_b", "On the Servers page, add a server by hand, or import a config link (unbar://), a JSON config, or a subscription; there is no QR scanning for adding servers on Windows. Unbar has no built-in server — it needs yours." },
            { "qs1_t", "Add your server" },
            { "qs2_b_proxy", "Proxy mode (orange) is selected in the sidebar. On the Home page, pick the server and press Connect; when the tags read “Protected” and “Proxy ready”, the tunnel and the local proxy are up." },
            { "qs2_b_vpn", "VPN mode (blue) is selected in the sidebar. On the Home page, pick the server and press Connect; when the tag reads “Protected”, the whole computer goes through the tunnel." },
            { "qs2_t", "Connect" },
            { "qs3_b_proxy", "Enter the SOCKS5 address in your browser or app so its traffic goes through the tunnel, or let the Windows system proxy that Connect set cover the apps that follow it. An app that ignores the proxy connects directly." },
            { "qs3_b_vpn", "In VPN mode there is nothing to set up in your apps; every app goes through the tunnel. To check, look at the country and IP chip on the Home status card." },
            { "qs3_t_proxy", "Set the proxy in your apps" },
            { "qs3_t_vpn", "Every app is covered" },
            { "qs_copy_proxy", "Copy proxy address" },
            { "qs_go_home", "Go to Home" },
            { "qs_title", "Quick start — three steps to connect" },
            { "quality", "Connection quality" },
            { "res_builtin", "Built-in" },
            { "res_custom_hint", "Type resolvers in any format, the app standardizes them (adds :53, removes extra spaces and symbols) and saves automatically. CIDR ranges are supported too — e.g. 0.0.0.0/24 scans the whole range." },
            { "res_mode_builtin", "Uses the built-in list of Iranian and public resolvers." },
            { "res_custom", "Custom" },
            { "resolvers_title", "Resolvers" },
            { "res_import", "Import" },
            { "resolvers_active", "Active resolvers" },
            { "save", "Save" },
            { "scan_btn", "Scan" },
            { "show", "Show" },
            { "hide", "Hide" },
            { "servers_empty_b", "Unbar ships with no pre-configured server. Add your own server (zone + Ed25519 public key) to connect." },
            { "servers_empty_add", "Add a server" },
            { "servers_empty_t", "No servers added" },
            { "scan_btn_long", "Scan resolvers" },
            { "scan_scanning", "Scanning…" },
            { "scan_finished", "Scan finished: {r} responding, {v} Soar-verified." },
            { "scan_no_server", "Add and select a server first — the scan vets resolvers against the selected server's config." },
            { "scan_start_fail", "Could not start the scan. See the log for details." },
            { "scan_stopped", "Scan stopped — results found so far are kept." },
            { "scan_s1", "Finding resolvers that answer" },
            { "scan_s2", "Checking they reach your server" },
            { "scan_s3", "Ranking and saving the best" },
            { "scan_stop", "Stop" },
            { "server_name", "Server name" },
            { "zone_lbl", "Zone (e.g. t.example.com)" },
            { "session_total", "Session total" },
            { "set_appearance", "Appearance & language" },
            { "set_conn", "Connection" },
            { "set_logs", "System & diagnostics" },
            { "settings_no_results", "Nothing in Settings matches that search." },
            { "settings_search_clear", "Clear settings search" },
            { "settings_search_ph", "Search settings…" },
            { "set_proxy", "Local SOCKS proxy" },
            { "set_resolvers", "Resolvers" },
            { "set_routing", "Routing" },
            { "sp_down", "Download" },
            { "sp_up", "Upload" },
            { "st_responding", "Responding: {n}" },
            { "st_saved", "Saved: {n}" },
            { "st_scanned", "Scanned: {x} / {y}" },
            { "st_verified", "Verified: {n}" },
            { "state_collapsed", "Collapsed" },
            { "state_expanded", "Expanded" },
            { "status_disconn", "Disconnecting…" },
            { "streams", "Streams" },
            { "sub_auto", "Auto-update when the app opens" },
            { "sub_badge", "Subscription" },
            { "sub_delete_b", "This subscription and its {n} servers will be removed. Your manual servers are not touched." },
            { "sub_delete_t", "Delete this subscription?" },
            { "sub_duplicate_url", "This subscription link has already been added." },
            { "sub_https", "Only HTTPS links are accepted." },
            { "sub_never", "Never updated" },
            { "sub_paste", "Paste" },
            { "sub_title", "Subscription" },
            { "sub_count_1", "Updated · {n} server" },
            { "sub_count_n", "Updated · {n} servers" },
            { "sub_failed", "Subscription update failed: {e}" },
            { "sub_err_new", "Invalid subscription link; only HTTPS links are accepted." },
            { "sub_refresh", "Refresh" },
            { "sub_refreshed_msg", "Updated · {a} servers from subscription." },
            { "sub_refreshed_skipped_msg", "Updated · {a} servers, {s} skipped." },
            { "sub_fetch", "While connected the list is fetched through the tunnel first; while disconnected it is fetched directly over HTTPS." },
            { "sub_updated_at", "Last updated: {d}" },
            { "sub_updating", "Updating…" },
            { "sub_url", "Subscription link" },
            { "sysproxy_restore", "Restore system proxy" },
            { "sysproxy_set", "Set system proxy" },
            { "test", "Test" },
            { "test_all_done", "Latency test finished." },
            { "test_all_running", "Testing all servers…" },
            { "test_result", "{name}: {ms} ms." },
            { "test_unreachable", "{name}: unreachable." },
                        { "share_qr_title", "Device connection QR" },
            { "share_qr_telegram", "Telegram" },
            { "share_qr_socks", "SOCKS5" },
            { "share_qr_manual", "Manual" },
            { "share_qr_socks_note", "Scan this code with the other device's proxy app; the device must be on the same Wi-Fi." },
            { "share_manual_type", "Proxy type" },
            { "share_manual_server", "Server" },
            { "share_port", "Port" },
            { "share_username", "Username" },
            { "share_password", "Password" },
            { "share_manual_note", "Use the same values in a browser or a proxy app." },
            { "share_qr_button", "Device connection QR" },
            { "share_qr_disconnected", "Unbar is not connected; this code will work after connecting." },
            { "tgproxy_set", "Set Telegram proxy" },
            { "tgproxy_save_first", "The proxy username or password has unsaved changes. Press Save first, then try again." },
            { "tgproxy_qr_note", "Scan this code with your phone camera to add the same proxy on the phone; the phone must be on the same Wi-Fi." },
            { "theme_dark", "Dark" },
            { "theme_high_contrast", "High contrast" },
            { "theme_light", "Light" },
            { "theme_system", "System" },
            { "toast_copied", "Copied to clipboard." },
            { "toast_no_server", "Add a server first." },
            { "toast_restart", "Changes apply from the next connection" },
            { "toast_saved", "Saved." },
            { "save_fail", "Could not save: {e}" },
            { "upd_fail", "Could not check for updates: {e}" },
            { "paste_fail", "Could not read the clipboard: {e}" },
            { "paste_empty", "The clipboard has no text." },
            { "link_open_fail", "Could not open the link." },
            { "sysproxy_fail", "Could not set the system proxy." },
            { "sysproxy_next", "The system proxy will apply on the next connect." },
            { "scan_ctrl_fail", "The core did not accept the scan request; the scan state did not change." },
            { "nettest_cancel_fail", "Could not cancel the network test; it is still running." },
            { "fastest_no_server", "Add a server first to use Fastest." },
            { "test_all_fail", "Testing all servers did not finish." },
            { "server_busy", "Not possible while connecting or switching mode." },
            { "edit_connected_note", "This server is connected; the change applies on the next connect." },
            { "sub_server_note", "This server comes from a subscription; refreshing it will overwrite this." },
            { "lang_system", "System" },
            { "ports_equal", "The SOCKS and HTTP ports cannot be the same." },
            { "resolver_invalid_n", "{n} invalid address(es) were removed." },
            { "toast_scan_done", "Scan complete." },
            { "toast_scan_stopped", "Scan stopped; results so far were kept" },
            { "toast_server_added", "Server added." },
            { "toast_server_deleted", "Server deleted." },
            { "toast_sub_updated", "Subscription updated." },
            { "topics_title", "Guide topics" },
            { "tray_connected", "Connected" },
            { "tray_connect", "Connect" },
            { "tray_disconnect", "Disconnect" },
            { "tray_exit", "Exit" },
            { "tray_show", "Show window" },
            { "upd_check", "Check for update" },
            { "upd_checking", "Checking for updates…" },
            { "upd_latest", "You have the latest version ({v})." },
            { "upd_new", "A newer version is available: {v}." },
            { "upd_title", "Updates" },
            { "upd_open", "Open the release page" },
            { "usage_month", "This month" },
            { "usage_today", "Today" },
            { "connection_mode", "Connection mode" },
            { "mode_vpn", "VPN" },
            { "mode_proxy", "Proxy" },
            { "vpn_unavailable", "VPN mode needs the all-users installation; it is not available in this per-user or portable copy. Proxy mode still works." },
            { "vpn_service_failed", "The VPN service did not start. Nothing connected and direct traffic was not released." },
            { "vpn_hold_title", "Traffic blocked (kill switch)" },
            { "vpn_hold_body", "The kill switch is holding direct traffic blocked. Retry, or release it explicitly." },
            { "vpn_release", "Release" },
            { "vpn_retry", "Retry" },
            { "vpn_released", "Kill switch released." },
            { "vpn_release_failed", "Releasing the kill switch failed; traffic is still blocked." },
            { "vpn_blocked_retry", "The VPN connection dropped and the kill switch is holding traffic blocked. Retry, or release it." },
            { "set_vpn", "Protection" },
            { "f_kill_switch", "Kill switch" },
            { "f_kill_switch_note", "Blocks all traffic if the connection drops." },
            { "f_lan_direct", "Local network direct" },
            { "f_lan_direct_note", "Printers, file shares and other local-network devices stay reachable outside the tunnel. Only takes effect while the kill switch is on." },
            { "vpn_settings_note", "VPN mode needs the limited Unbar VPN service registered by the all-users installation. A per-user or portable copy is Proxy-only." },
            { "vpn_next_connect", "Applies from the next VPN connection." },
            { "bypass_invalid", "The bypass list is not valid: each entry must be a domain (with a dot), an IP, or a CIDR; at most 512 entries. Nothing was saved." },
            { "manual_server", "Server" },
            { "manual_name_optional", "Server name" },
            { "manual_zone", "Zone (e.g. t.example.com)" },
            { "manual_pubkey", "Server public key (Base64 Ed25519)" },
            { "manual_test", "Test connection" },
            { "manual_testing", "Testing…" },
            { "manual_test_ok", "The server answered: {ms} ms. You can add it now." },
            { "manual_test_fail", "The server did not answer the test. You can still add it." },
            { "home_vpn_title", "VPN" },
            { "home_vpn_running", "Running" },
            { "home_vpn_stopped", "Stopped" },
            { "home_vpn_note", "In VPN mode the computer's traffic goes through the tunnel and the system proxy stays off. Turn on “Share connection (LAN)” in Settings to let other devices use the proxy." },
            { "home_vpn_lan_note", "Share connection (LAN) is on: devices on your local network can use the proxy below; this computer's traffic goes through the VPN and the system proxy stays off." },
            { "connect_failed", "Connecting failed. See the log for details." },
            { "vpn_core_died_hold", "The Unbar core stopped suddenly and the kill switch is holding traffic blocked. Retry from the sidebar, or release the kill switch." },
        };

        // The language the UI actually shows: the stored choice
        // ("fa" / "en"), or — when nothing is stored ("system" / empty)
        // — the Windows UI language (Persian if it is fa, else English).
        // This matches the preview's default-language rule.
        public static string EffectiveLanguage
        {
            get
            {
                string stored = null;
                try
                {
                    AppState state = AppState.Current;
                    if (state != null && state.Settings != null) stored = state.Settings.Language;
                }
                catch (Exception)
                {
                    stored = null;
                }
                if (string.Equals(stored, "fa", StringComparison.OrdinalIgnoreCase)) return "fa";
                if (string.Equals(stored, "en", StringComparison.OrdinalIgnoreCase)) return "en";
                // "system" / empty / unknown: follow Windows.
                try
                {
                    if (string.Equals(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, "fa",
                        StringComparison.OrdinalIgnoreCase)) return "fa";
                }
                catch (Exception)
                {
                    // Fall through to English.
                }
                return "en";
            }
        }

        public static bool IsPersian
        {
            get { return string.Equals(EffectiveLanguage, "fa", StringComparison.OrdinalIgnoreCase); }
        }

        public static FlowDirection Direction
        {
            get { return IsPersian ? FlowDirection.RightToLeft : FlowDirection.LeftToRight; }
        }

        // Look up one label. Falls back to English, then to the key
        // itself (never throws, never returns null).
        public static string Get(string key)
        {
            if (string.IsNullOrEmpty(key)) return string.Empty;
            string value;
            if (IsPersian && (Fa.TryGetValue(key, out value) || FaParity.TryGetValue(key, out value))) return value;
            if (En.TryGetValue(key, out value) || EnParity.TryGetValue(key, out value)) return value;
            if (Fa.TryGetValue(key, out value) || FaParity.TryGetValue(key, out value)) return value;
            return key;
        }

        // Persian digits in FA, Latin digits in EN (the preview's
        // faNum): numbers render as ۱۲۳ in Persian, 123 in English.
        // Units stay Latin ("ms", "KB/s"). Apply to numbers only —
        // never to identifiers such as versions or addresses.
        private static readonly string[] PersianDigits = { "۰", "۱", "۲", "۳", "۴", "۵", "۶", "۷", "۸", "۹" };

        public static string FaNum(string value)
        {
            if (!IsPersian || string.IsNullOrEmpty(value)) return value;
            var sb = new System.Text.StringBuilder(value.Length);
            foreach (char c in value)
            {
                if (c >= '0' && c <= '9') sb.Append(PersianDigits[c - '0']);
                else sb.Append(c);
            }
            return sb.ToString();
        }

        // Get + fill one {named} placeholder.
        public static string F(string key, string name1, object value1)
        {
            return Get(key).Replace("{" + name1 + "}",
                value1 == null ? string.Empty : value1.ToString());
        }

        // Get + fill two {named} placeholders.
        public static string F(string key, string name1, object value1, string name2, object value2)
        {
            return Get(key)
                .Replace("{" + name1 + "}", value1 == null ? string.Empty : value1.ToString())
                .Replace("{" + name2 + "}", value2 == null ? string.Empty : value2.ToString());
        }

        // Get + fill three {named} placeholders.
        public static string F(string key, string name1, object value1, string name2, object value2, string name3, object value3)
        {
            return Get(key)
                .Replace("{" + name1 + "}", value1 == null ? string.Empty : value1.ToString())
                .Replace("{" + name2 + "}", value2 == null ? string.Empty : value2.ToString())
                .Replace("{" + name3 + "}", value3 == null ? string.Empty : value3.ToString());
        }

        // Get + fill four {named} placeholders.
        public static string F(string key, string name1, object value1, string name2, object value2, string name3, object value3, string name4, object value4)
        {
            return Get(key)
                .Replace("{" + name1 + "}", value1 == null ? string.Empty : value1.ToString())
                .Replace("{" + name2 + "}", value2 == null ? string.Empty : value2.ToString())
                .Replace("{" + name3 + "}", value3 == null ? string.Empty : value3.ToString())
                .Replace("{" + name4 + "}", value4 == null ? string.Empty : value4.ToString());
        }
    }

    // Accessible name + tooltip for icon-only (and otherwise
    // ambiguous) buttons, always set together from the same
    // localized string so a screen reader and a hover agree, in
    // the current language. Callers re-apply it wherever they
    // re-apply the button's other labels (Refresh / rebuild), so
    // a language switch updates it like every other label.
    // Accessibility (Android 1.1.1 TalkBack parity, Narrator on
    // Windows): every control carries a name, switches announce
    // their state through the toggle pattern, headings are marked,
    // and live regions announce connection/scan/error changes.
    public static class A11y
    {
        public static void Label(FrameworkElement element, string text)
        {
            if (element == null) return;
            AutomationProperties.SetName(element, text);
            element.ToolTip = text;
        }

        // Name only, no tooltip: text fields and chips whose
        // visible label already explains them on hover.
        public static void Name(FrameworkElement element, string text)
        {
            if (element == null) return;
            AutomationProperties.SetName(element, text);
        }

        public static void Help(FrameworkElement element, string text)
        {
            if (element == null) return;
            AutomationProperties.SetHelpText(element, text);
        }

        public static void Expanded(FrameworkElement element, bool expanded)
        {
            if (element == null) return;
            AutomationProperties.SetItemStatus(element,
                Strings.Get(expanded ? "state_expanded" : "state_collapsed"));
        }


        // HeadingLevel exists only in .NET Framework 4.8.1+ /
        // modern .NET; this app targets 4.8 for Windows 7, so
        // call it by reflection when the runtime offers it and
        // stay silent (GroupBox names still apply) when not.
        private static System.Reflection.MethodInfo _setHeadingLevel;
        private static bool _headingLevelProbed;

        public static void Heading(FrameworkElement element)
        {
            if (element == null) return;
            if (!_headingLevelProbed)
            {
                _headingLevelProbed = true;
                _setHeadingLevel = typeof(AutomationProperties)
                    .GetMethod("SetHeadingLevel");
            }
            if (_setHeadingLevel == null) return;
            var levelType = _setHeadingLevel.GetParameters()[1].ParameterType;
            _setHeadingLevel.Invoke(null, new object[]
            {
                element, System.Enum.ToObject(levelType, 1)
            });
        }


        // WPF never raises LiveRegionChanged itself: setting
        // LiveSetting alone is silent in Narrator. Call this
        // after the text and visibility are final.
        public static void Announce(FrameworkElement element)
        {
            if (element == null) return;
            var peer = System.Windows.Automation.Peers
                .FrameworkElementAutomationPeer.FromElement(element)
                ?? System.Windows.Automation.Peers
                    .FrameworkElementAutomationPeer.CreatePeerForElement(element);
            if (peer != null)
                peer.RaiseAutomationEvent(
                    System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
        }

        public static void Selected(FrameworkElement element, bool selected)
        {
            if (element == null) return;
            AutomationProperties.SetItemStatus(element,
                selected ? Strings.Get("a11y_selected") : Strings.Get("a11y_not_selected"));
        }

    }
}
