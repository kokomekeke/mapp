using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;

namespace GMap.NET.MapProviders.HFsystem
{
    /// <summary>
    ///     A vektoros térkép állítható megjelenése: országok színezése és határvonalak.
    ///     Az értékek a HFsystemMap.ini-ből jönnek, futás közben is módosíthatók
    ///     (utána HFsystemMapProvider.NotifyStyleChanged()).
    /// </summary>
    public sealed class HFsystemStyle
    {
        /// <summary>
        ///     Alapszínek az országokhoz (Natural Earth MAPCOLOR9 index 1..9 szerint), úgy választva,
        ///     hogy a szomszédos országok mindig különböző színt kapjanak. Világos pasztell, hogy a
        ///     feliratok és utak jól látsszanak rajta.
        /// </summary>
        public readonly Color[] Palette =
        {
            Color.FromArgb(243, 227, 195), // 1 homok
            Color.FromArgb(221, 235, 203), // 2 világoszöld
            Color.FromArgb(242, 214, 214), // 3 rózsaszín
            Color.FromArgb(227, 220, 240), // 4 levendula
            Color.FromArgb(246, 237, 184), // 5 sárga
            Color.FromArgb(230, 213, 195), // 6 drapp
            Color.FromArgb(213, 234, 223), // 7 menta
            Color.FromArgb(240, 220, 232), // 8 mályva
            Color.FromArgb(232, 232, 208)  // 9 khaki
        };

        /// <summary>
        ///     Egyedi országszínek ISO kód szerint (pl. "HU" vagy "HUN"). INI: CountryColor.HU=#F4E3C1
        /// </summary>
        public readonly Dictionary<string, Color> CountryColors = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        ///     Az országszínezés legnagyobb zoomszintje. Az országterületek a Natural Earth 1:10 millió
        ///     méretarányú adataiból jönnek, nagy nagyításon a határ mentén eltérhetnek a csempék pontos
        ///     határvonalától, ezért e felett nem színez. INI: CountryFillMaxZoom
        /// </summary>
        public int CountryFillMaxZoom = 12;

        /// <summary>
        ///     Országhatár vastagsága pixelben (admin_level 2). INI: CountryBorderWidth
        /// </summary>
        public float CountryBorderWidth = 2.0f;

        /// <summary>
        ///     Megye-/tartományhatár vastagsága pixelben (admin_level 3-4). INI: RegionBorderWidth
        /// </summary>
        public float RegionBorderWidth = 1.0f;

        /// <summary>
        ///     Határvonalak színe. INI: BorderColor=#A078AA
        /// </summary>
        public Color BorderColor = Color.FromArgb(160, 120, 170);

        public Color GetCountryColor(CountryShape c)
        {
            if (CountryColors.TryGetValue(c.Key, out var col) || CountryColors.TryGetValue(c.A3, out col))
                return col;

            int i = Math.Max(1, Math.Min(Palette.Length, (int)c.MapColor)) - 1;
            return Palette[i];
        }

        /// <summary>
        ///     "#RRGGBB", "#AARRGGBB", "R,G,B" vagy színnév (pl. LightGreen)
        /// </summary>
        public static bool TryParseColor(string s, out Color color)
        {
            color = Color.Empty;
            s = (s ?? string.Empty).Trim();
            if (s.Length == 0)
                return false;

            try
            {
                if (s.StartsWith("#"))
                {
                    string h = s.Substring(1);
                    if (h.Length == 6 &&
                        int.TryParse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb))
                    {
                        color = Color.FromArgb(255, (rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
                        return true;
                    }

                    if (h.Length == 8 &&
                        int.TryParse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int argb))
                    {
                        color = Color.FromArgb(argb);
                        return true;
                    }

                    return false;
                }

                var parts = s.Split(',');
                if (parts.Length == 3 &&
                    byte.TryParse(parts[0].Trim(), out byte r) &&
                    byte.TryParse(parts[1].Trim(), out byte g) &&
                    byte.TryParse(parts[2].Trim(), out byte b))
                {
                    color = Color.FromArgb(r, g, b);
                    return true;
                }

                var named = Color.FromName(s);
                if (named.IsKnownColor)
                {
                    color = named;
                    return true;
                }
            }
            catch (Exception)
            {
                // hibás érték: marad az alapértelmezés
            }

            return false;
        }
    }
}
