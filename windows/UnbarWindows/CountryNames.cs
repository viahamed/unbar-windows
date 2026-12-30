using System;
using System.Collections.Generic;
using System.Globalization;

namespace UnbarWindows
{
    // Home shows the server country's full name instead
    // of its two-letter code. English comes from RegionInfo; Persian
    // uses the table below for the usual server countries and falls
    // back to the English name.
    public static class CountryNames
    {
        private static readonly Dictionary<string, string> Fa = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "AE", "امارات متحده عربی" }, { "AM", "ارمنستان" }, { "AT", "اتریش" }, { "AU", "استرالیا" },
            { "BE", "بلژیک" }, { "BG", "بلغارستان" }, { "BR", "برزیل" }, { "CA", "کانادا" },
            { "CH", "سوئیس" }, { "CN", "چین" }, { "CZ", "چک" }, { "DE", "آلمان" },
            { "DK", "دانمارک" }, { "EE", "استونی" }, { "ES", "اسپانیا" }, { "FI", "فنلاند" },
            { "FR", "فرانسه" }, { "GB", "بریتانیا" }, { "GE", "گرجستان" }, { "GR", "یونان" },
            { "HK", "هنگ کنگ" }, { "HU", "مجارستان" }, { "IE", "ایرلند" }, { "IN", "هند" },
            { "IQ", "عراق" }, { "IR", "ایران" }, { "IS", "ایسلند" }, { "IT", "ایتالیا" },
            { "JP", "ژاپن" }, { "KR", "کره جنوبی" }, { "KZ", "قزاقستان" }, { "LT", "لیتوانی" },
            { "LU", "لوکزامبورگ" }, { "LV", "لتونی" }, { "MD", "مولداوی" }, { "MY", "مالزی" },
            { "NL", "هلند" }, { "NO", "نروژ" }, { "OM", "عمان" }, { "PL", "لهستان" },
            { "PT", "پرتغال" }, { "QA", "قطر" }, { "RO", "رومانی" }, { "RS", "صربستان" },
            { "RU", "روسیه" }, { "SA", "عربستان سعودی" }, { "SE", "سوئد" }, { "SG", "سنگاپور" },
            { "SK", "اسلواکی" }, { "TR", "ترکیه" }, { "UA", "اوکراین" }, { "US", "ایالات متحده" },
            { "ZA", "آفریقای جنوبی" }, { "AL", "آلبانی" }, { "BA", "بوسنی و هرزگوین" },
            { "BY", "بلاروس" }, { "CY", "قبرس" }, { "HR", "کرواسی" }, { "ME", "مونته‌نگرو" }, { "MK", "مقدونیه شمالی" },
            { "MT", "مالت" }, { "SI", "اسلوونی" }
        };

        // The full name for a two-letter code, the code itself when it is
        // unknown, or "" for no code.
        public static string FullName(string code)
        {
            string c = (code ?? string.Empty).Trim();
            if (c.Length == 0) return string.Empty;
            string fa;
            if (Strings.IsPersian && Fa.TryGetValue(c, out fa)) return fa;
            if (c.Length != 2) return c;
            try
            {
                return new RegionInfo(c.ToUpperInvariant()).EnglishName;
            }
            catch (ArgumentException)
            {
                return c.ToUpperInvariant();
            }
        }
    }
}
