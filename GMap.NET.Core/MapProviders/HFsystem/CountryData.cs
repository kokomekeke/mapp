using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;

namespace GMap.NET.MapProviders.HFsystem
{
    /// <summary>
    ///     Egy ország területe (Natural Earth admin-0, 1:10 millió), normalizált Web Mercator
    ///     koordinátákban (x, y: 0..1).
    /// </summary>
    public sealed class CountryShape
    {
        /// <summary>ISO 3166-1 alpha-2 kód (pl. HU); ahol nincs, a háromjegyű kód</summary>
        public string Key;

        /// <summary>háromjegyű kód (pl. HUN)</summary>
        public string A3;

        public string Name;

        /// <summary>Natural Earth MAPCOLOR9 (1..9): a szomszédos országoknak különböző</summary>
        public byte MapColor;

        public readonly List<CountryPolygon> Polygons = new List<CountryPolygon>();
        public float MinX = float.MaxValue, MinY = float.MaxValue, MaxX = float.MinValue, MaxY = float.MinValue;
    }

    public sealed class CountryPolygon
    {
        /// <summary>gyűrűk: [x0, y0, x1, y1, ...]; az első a külső határ, a többi lyuk</summary>
        public readonly List<float[]> Rings = new List<float[]>();

        public float MinX = float.MaxValue, MinY = float.MaxValue, MaxX = float.MinValue, MaxY = float.MinValue;
    }

    /// <summary>
    ///     Az országterületek betöltése a program mappájában lévő HFsystemCountries.bin fájlból
    ///     (első használatkor, egyszer). Ha a fájl hiányzik, az országszínezés egyszerűen kimarad.
    /// </summary>
    public static class CountryData
    {
        public const string FileName = "HFsystemCountries.bin";

        static readonly Lazy<List<CountryShape>> _countries = new Lazy<List<CountryShape>>(Load);

        /// <summary>
        ///     az országok listája; null, ha az adatfájl nem érhető el
        /// </summary>
        public static List<CountryShape> Countries
        {
            get { return _countries.Value; }
        }

        static List<CountryShape> Load()
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, FileName);
            try
            {
                if (!File.Exists(path))
                {
                    Debug.WriteLine("CountryData: nincs " + path);
                    return null;
                }

                using (var r = new BinaryReader(File.OpenRead(path), Encoding.UTF8))
                {
                    if (Encoding.ASCII.GetString(r.ReadBytes(4)) != "HFC1")
                        throw new InvalidDataException("ismeretlen formátum");

                    int count = r.ReadInt32();
                    var list = new List<CountryShape>(count);
                    for (int c = 0; c < count; c++)
                    {
                        var shape = new CountryShape
                        {
                            Key = r.ReadString(),
                            A3 = r.ReadString(),
                            Name = r.ReadString(),
                            MapColor = r.ReadByte()
                        };

                        int polyCount = r.ReadInt32();
                        for (int p = 0; p < polyCount; p++)
                        {
                            var poly = new CountryPolygon();
                            int ringCount = r.ReadInt32();
                            for (int g = 0; g < ringCount; g++)
                            {
                                int n = r.ReadInt32();
                                var ring = new float[n * 2];
                                for (int i = 0; i < n; i++)
                                {
                                    float x = r.ReadSingle(), y = r.ReadSingle();
                                    ring[2 * i] = x;
                                    ring[2 * i + 1] = y;
                                    if (x < poly.MinX) poly.MinX = x;
                                    if (x > poly.MaxX) poly.MaxX = x;
                                    if (y < poly.MinY) poly.MinY = y;
                                    if (y > poly.MaxY) poly.MaxY = y;
                                }

                                poly.Rings.Add(ring);
                            }

                            shape.Polygons.Add(poly);
                            shape.MinX = Math.Min(shape.MinX, poly.MinX);
                            shape.MaxX = Math.Max(shape.MaxX, poly.MaxX);
                            shape.MinY = Math.Min(shape.MinY, poly.MinY);
                            shape.MaxY = Math.Max(shape.MaxY, poly.MaxY);
                        }

                        list.Add(shape);
                    }

                    return list;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("CountryData: " + ex.Message);
                return null;
            }
        }

        /// <summary>
        ///     Egy ország területének gyűrűi a megadott csempe pixelkoordinátáiban, a csempe
        ///     (kissé kibővített) téglalapjára vágva. Üres, ha az ország nem esik a csempére.
        /// </summary>
        /// <param name="zoom">a csempe zoomszintje</param>
        /// <param name="tileX">a csempe X indexe</param>
        /// <param name="tileY">a csempe Y indexe</param>
        /// <param name="size">a csempe mérete pixelben (256)</param>
        internal static List<PointF[]> GetTileRings(CountryShape c, int zoom, long tileX, long tileY, int size)
        {
            var ret = new List<PointF[]>();

            double n = Math.Pow(2, zoom);
            double x0 = tileX / n, y0 = tileY / n, x1 = (tileX + 1) / n, y1 = (tileY + 1) / n;
            if (c.MaxX < x0 || c.MinX > x1 || c.MaxY < y0 || c.MinY > y1)
                return ret;

            double scale = n * size;
            const float pad = 4f;

            foreach (var poly in c.Polygons)
            {
                if (poly.MaxX < x0 || poly.MinX > x1 || poly.MaxY < y0 || poly.MinY > y1)
                    continue;

                foreach (var ring in poly.Rings)
                {
                    // vetítés pixelre + ritkítás (fél pixelnél közelebbi pontok elhagyása)
                    var pts = new List<PointF>(ring.Length / 2);
                    float lastX = float.NaN, lastY = float.NaN;
                    for (int i = 0; i < ring.Length; i += 2)
                    {
                        float px = (float)(ring[i] * scale - tileX * (double)size);
                        float py = (float)(ring[i + 1] * scale - tileY * (double)size);
                        if (pts.Count > 0 && Math.Abs(px - lastX) < 0.5f && Math.Abs(py - lastY) < 0.5f)
                            continue;
                        pts.Add(new PointF(px, py));
                        lastX = px;
                        lastY = py;
                    }

                    var clipped = Clip(pts, -pad, -pad, size + pad, size + pad);
                    if (clipped.Count >= 3)
                        ret.Add(clipped.ToArray());
                }
            }

            return ret;
        }

        /// <summary>
        ///     Sutherland–Hodgman poligonvágás téglalapra
        /// </summary>
        static List<PointF> Clip(List<PointF> poly, float minX, float minY, float maxX, float maxY)
        {
            var output = poly;
            for (int edge = 0; edge < 4 && output.Count > 0; edge++)
            {
                var input = output;
                output = new List<PointF>(input.Count);
                var prev = input[input.Count - 1];
                foreach (var cur in input)
                {
                    bool curIn = Inside(cur, edge, minX, minY, maxX, maxY);
                    bool prevIn = Inside(prev, edge, minX, minY, maxX, maxY);
                    if (curIn)
                    {
                        if (!prevIn)
                            output.Add(Intersect(prev, cur, edge, minX, minY, maxX, maxY));
                        output.Add(cur);
                    }
                    else if (prevIn)
                    {
                        output.Add(Intersect(prev, cur, edge, minX, minY, maxX, maxY));
                    }

                    prev = cur;
                }
            }

            return output;
        }

        static bool Inside(PointF p, int edge, float minX, float minY, float maxX, float maxY)
        {
            switch (edge)
            {
                case 0: return p.X >= minX;
                case 1: return p.X <= maxX;
                case 2: return p.Y >= minY;
                default: return p.Y <= maxY;
            }
        }

        static PointF Intersect(PointF a, PointF b, int edge, float minX, float minY, float maxX, float maxY)
        {
            float t;
            switch (edge)
            {
                case 0:
                    t = (minX - a.X) / (b.X - a.X);
                    return new PointF(minX, a.Y + t * (b.Y - a.Y));
                case 1:
                    t = (maxX - a.X) / (b.X - a.X);
                    return new PointF(maxX, a.Y + t * (b.Y - a.Y));
                case 2:
                    t = (minY - a.Y) / (b.Y - a.Y);
                    return new PointF(a.X + t * (b.X - a.X), minY);
                default:
                    t = (maxY - a.Y) / (b.Y - a.Y);
                    return new PointF(a.X + t * (b.X - a.X), maxY);
            }
        }
    }
}
