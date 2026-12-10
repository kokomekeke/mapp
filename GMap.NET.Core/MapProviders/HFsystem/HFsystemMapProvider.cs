using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Xml;
using GMap.NET.Entity;
using GMap.NET.Internals;
using GMap.NET.MapProviders.HFsystem;
using GMap.NET.Projections;
using Newtonsoft.Json;

namespace GMap.NET.MapProviders
{
    /// <summary>
    ///     OpenStreetMap provider - http://www.openstreetmap.org/
    /// </summary>
    public class HFsystemMapProvider : OpenStreetMapProviderBase
    {
        public static readonly HFsystemMapProvider Instance;

        HFsystemMapProvider()
        {
            // Az INI-t az exe mappájából olvassuk, nem az aktuális munkakönyvtárból
            LoadParameters(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "HFsystemMap.ini"));

            // Vektoros módban a kirajzolt kép a bekapcsolt rétegektől függ, ezért a GMap lemezes
            // csempe-gyorsítótárát nem használjuk (különben rétegváltás után a régi kép jönne vissza).
            // A letöltött .pbf adatokat a provider maga tartja a memóriában (lásd _pbfCache).
            BypassCache = IsVectorTileUrl;
        }

        #region kezdőnézet

        /// <summary>
        ///     Ha meg van adva (INI: StartLatitude, StartLongitude, StartZoom), az alkalmazás
        ///     mindig ide indul a HFsystemMap térképpel, a legutóbb elmentett nézet helyett.
        /// </summary>
        public double? StartLatitude { get; set; }

        public double? StartLongitude { get; set; }

        public double? StartZoom { get; set; }

        public bool HasStartView
        {
            get { return StartLatitude.HasValue && StartLongitude.HasValue && StartZoom.HasValue; }
        }

        static double? ParseIniDouble(string s)
        {
            s = (s ?? string.Empty).Trim().Replace(',', '.');
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : (double?)null;
        }

        #endregion

        #region rétegek

        HFsystemLayers _visibleLayers = HFsystemLayers.All;

        /// <summary>
        ///     A kirajzolt rétegek. INI kulcsok: Layer.&lt;név&gt;=1/0, pl. Layer.StreetNames=0
        ///     Változtatás után a térképet újra kell tölteni (lásd LayersChanged).
        /// </summary>
        public HFsystemLayers VisibleLayers
        {
            get { return _visibleLayers; }
            set
            {
                if (_visibleLayers != value)
                {
                    _visibleLayers = value;
                    LayersChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        public bool IsLayerVisible(HFsystemLayers layer)
        {
            return (_visibleLayers & layer) == layer;
        }

        public void SetLayerVisible(HFsystemLayers layer, bool visible)
        {
            VisibleLayers = visible ? _visibleLayers | layer : _visibleLayers & ~layer;
        }

        /// <summary>
        ///     a látható rétegek vagy a megjelenés (Style) megváltozott; a térképet újra kell rajzolni
        /// </summary>
        public event EventHandler LayersChanged;

        /// <summary>
        ///     Megjelenés: országszínek, határvonalak vastagsága és színe. Futás közbeni módosítás után
        ///     hívd meg a NotifyStyleChanged()-et.
        /// </summary>
        public HFsystemStyle Style { get; } = new HFsystemStyle();

        public void NotifyStyleChanged()
        {
            LayersChanged?.Invoke(this, EventArgs.Empty);
        }

        #endregion

        #region csempeadatok: memória- és lemezgyorsítótár, letöltés

        // 1) feldolgozott csempék (rétegváltáskor és túlnagyításnál nem kell újra dekódolni)
        const int ParsedCacheMaxTiles = 48;
        readonly Dictionary<string, VectorTile> _parsedCache = new Dictionary<string, VectorTile>();
        readonly LinkedList<string> _parsedOrder = new LinkedList<string>();

        // 2) nyers .pbf bájtok a memóriában
        const int PbfCacheMaxTiles = 2000;
        readonly Dictionary<string, byte[]> _pbfCache = new Dictionary<string, byte[]>();
        readonly LinkedList<string> _pbfCacheOrder = new LinkedList<string>();

        // 3) a szerveren nem létező (404) csempék: ebben a futásban nem kérjük le újra
        readonly HashSet<string> _notFound = new HashSet<string>();

        readonly object _pbfCacheLock = new object();

        /// <summary>
        ///     A letöltött .pbf csempék mentése lemezre, így a következő indításkor nem kell újra
        ///     letölteni őket (és szerver nélkül is látszanak a már bejárt területek). INI: PbfDiskCache=1/0
        /// </summary>
        public bool PbfDiskCache { get; set; } = true;

        /// <summary>
        ///     Ennyi nap után a lemezen tárolt csempét újra letölti. INI: PbfDiskCacheDays
        /// </summary>
        public int PbfDiskCacheDays { get; set; } = 30;

        /// <summary>
        ///     A lemezes gyorsítótár mappája. INI: PbfDiskCacheDir (üres = %LOCALAPPDATA%\SgxMap\HFsystemCache)
        /// </summary>
        public string PbfDiskCacheDir { get; set; } =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SgxMap", "HFsystemCache");

        VectorTile GetParsedTile(string url)
        {
            lock (_pbfCacheLock)
            {
                if (_parsedCache.TryGetValue(url, out var t))
                    return t;
            }

            var tile = VectorTile.Parse(GetPbfCached(url));

            lock (_pbfCacheLock)
            {
                if (!_parsedCache.ContainsKey(url))
                {
                    _parsedCache[url] = tile;
                    _parsedOrder.AddLast(url);
                    while (_parsedOrder.Count > ParsedCacheMaxTiles)
                    {
                        _parsedCache.Remove(_parsedOrder.First.Value);
                        _parsedOrder.RemoveFirst();
                    }
                }
                else
                {
                    tile = _parsedCache[url];
                }
            }

            return tile;
        }

        byte[] GetPbfCached(string url)
        {
            lock (_pbfCacheLock)
            {
                if (_pbfCache.TryGetValue(url, out var cached))
                    return cached;
                if (_notFound.Contains(url))
                    throw NotFoundException();
            }

            byte[] data = ReadDiskCache(url);
            if (data == null)
            {
                try
                {
                    data = DownloadPbf(url);
                }
                catch (WebException ex) when (ex.Message.Contains("(404)"))
                {
                    lock (_pbfCacheLock)
                        _notFound.Add(url);
                    throw;
                }

                WriteDiskCache(url, data);
            }

            lock (_pbfCacheLock)
            {
                if (!_pbfCache.ContainsKey(url))
                {
                    _pbfCache[url] = data;
                    _pbfCacheOrder.AddLast(url);
                    while (_pbfCacheOrder.Count > PbfCacheMaxTiles)
                    {
                        _pbfCache.Remove(_pbfCacheOrder.First.Value);
                        _pbfCacheOrder.RemoveFirst();
                    }
                }
            }

            return data;
        }

        /// <summary>
        ///     A GMap a "(404) Not Found" szövegből ismeri fel a hiányzó csempét (és ekkor a szülőcsempét
        ///     nagyítja), ezért pontosan ilyen üzenetű kivételt dobunk.
        /// </summary>
        static WebException NotFoundException()
        {
            return new WebException("The remote server returned an error: (404) Not Found.", WebExceptionStatus.ProtocolError);
        }

        #region HTTP (közös, tartós kapcsolatú kliens)

        static System.Net.Http.HttpClient _http;
        static readonly object _httpLock = new object();

        System.Net.Http.HttpClient Http
        {
            get
            {
                lock (_httpLock)
                {
                    if (_http == null)
                    {
                        var handler = new System.Net.Http.HttpClientHandler
                        {
                            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                            MaxConnectionsPerServer = 8
                        };
                        if (WebProxy != null)
                        {
                            handler.Proxy = WebProxy;
                            handler.UseProxy = true;
                        }

                        if (Credential != null)
                        {
                            handler.Credentials = Credential;
                            handler.PreAuthenticate = true;
                        }

                        _http = new System.Net.Http.HttpClient(handler)
                        {
                            Timeout = TimeSpan.FromMilliseconds(Math.Max(1000, TimeoutMs * 6))
                        };
                        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
                        if (!string.IsNullOrEmpty(RefererUrl))
                            _http.DefaultRequestHeaders.TryAddWithoutValidation("Referer", RefererUrl);
                        if (!string.IsNullOrEmpty(YoursClientName))
                            _http.DefaultRequestHeaders.TryAddWithoutValidation("X-Yours-client", YoursClientName);
                    }

                    return _http;
                }
            }
        }

        byte[] DownloadPbf(string url)
        {
            System.Net.Http.HttpResponseMessage resp;
            try
            {
                resp = Http.GetAsync(url).ConfigureAwait(false).GetAwaiter().GetResult();
            }
            catch (System.Net.Http.HttpRequestException ex)
            {
                throw new WebException(ex.Message, ex, WebExceptionStatus.ConnectFailure, null);
            }
            catch (System.Threading.Tasks.TaskCanceledException ex)
            {
                throw new WebException("Időtúllépés: " + url, ex, WebExceptionStatus.Timeout, null);
            }

            using (resp)
            {
                if (resp.StatusCode == HttpStatusCode.NotFound)
                    throw NotFoundException();
                if (!resp.IsSuccessStatusCode)
                    throw new WebException("The remote server returned an error: (" + (int)resp.StatusCode + ") " +
                                           resp.ReasonPhrase + ".", WebExceptionStatus.ProtocolError);

                byte[] data = resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false).GetAwaiter().GetResult();

                // gzip, ha a szerver Content-Encoding nélkül küldte tömörítve
                if (data.Length > 2 && data[0] == 0x1F && data[1] == 0x8B)
                {
                    using (var gz = new System.IO.Compression.GZipStream(new MemoryStream(data),
                        System.IO.Compression.CompressionMode.Decompress))
                    using (var unzipped = new MemoryStream())
                    {
                        gz.CopyTo(unzipped);
                        data = unzipped.ToArray();
                    }
                }

                Debug.WriteLine("HFsystem pbf [" + data.Length + " B]: " + url);
                return data;
            }
        }

        #endregion

        #region lemezes gyorsítótár

        string DiskCachePath(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return null;

            string host = uri.Host + (uri.IsDefaultPort ? string.Empty : "_" + uri.Port);
            string rel = uri.AbsolutePath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
            foreach (char c in Path.GetInvalidPathChars())
                rel = rel.Replace(c, '_');
            return Path.Combine(PbfDiskCacheDir, host, rel);
        }

        byte[] ReadDiskCache(string url)
        {
            if (!PbfDiskCache)
                return null;

            try
            {
                string path = DiskCachePath(url);
                if (path == null || !File.Exists(path))
                    return null;
                if (PbfDiskCacheDays > 0 && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromDays(PbfDiskCacheDays))
                    return null;
                return File.ReadAllBytes(path);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("HFsystem disk cache read: " + ex.Message);
                return null;
            }
        }

        void WriteDiskCache(string url, byte[] data)
        {
            if (!PbfDiskCache || data == null)
                return;

            try
            {
                string path = DiskCachePath(url);
                if (path == null)
                    return;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllBytes(tmp, data);
                if (File.Exists(path))
                    File.Delete(path);
                File.Move(tmp, path);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("HFsystem disk cache write: " + ex.Message);
            }
        }

        #endregion

        /// <summary>
        ///     a memóriában tartott csempék és a "nem létező csempe" lista törlése
        ///     (pl. ha a szerveren frissültek az adatok); a lemezes gyorsítótárat nem törli
        /// </summary>
        public void ClearPbfCache()
        {
            lock (_pbfCacheLock)
            {
                _pbfCache.Clear();
                _pbfCacheOrder.Clear();
                _parsedCache.Clear();
                _parsedOrder.Clear();
                _notFound.Clear();
            }
        }

        #endregion

        static HFsystemMapProvider()
        {
            Instance = new HFsystemMapProvider();
        }

        #region GMapProvider Members

        public override Guid Id
        {
            get;
        } = new Guid("5649E1B3-20E0-435D-9A25-0CD8B82DB2F1");


        private string _name = "HFsystemMap";

        public override string Name
        {
            get { return _name; }
        }// = "HFsystemMap";

        public string YoursClientName { get; set; }

        #region szerver paraméterek (HFsystemMap.ini)

        /// <summary>
        ///     http vagy https. INI kulcs: Protocol
        /// </summary>
        public string Protocol { get; set; } = "http";

        /// <summary>
        ///     A csempeszerver IP címe vagy gépneve. INI kulcs: ServerIp
        /// </summary>
        public string ServerIp { get; set; } = "localhost";

        /// <summary>
        ///     A csempeszerver portja; 0 = nincs megadva (http: 80, https: 443). INI kulcs: ServerPort
        /// </summary>
        public int ServerPort { get; set; } = 80;

        /// <summary>
        ///     A csempék útvonala a szerveren, a {z}/{x}/{y} előtt (pl. data/v3). INI kulcs: TilePath
        /// </summary>
        public string TilePath { get; set; } = "data/v3";

        /// <summary>
        ///     A csempék formátuma (fájlkiterjesztés): pbf / mvt = vektoros, a program rajzolja ki;
        ///     png / jpg = kész kép a szervertől. INI kulcs: TileFormat
        /// </summary>
        public string TileFormat { get; set; } = "pbf";

        /// <summary>
        ///     IP[:port] egyben (régi INI kulcs: ServerUrl)
        /// </summary>
        public string ServerUrl
        {
            get { return ServerPort > 0 ? ServerIp + ":" + ServerPort : ServerIp; }
            set
            {
                string v = (value ?? string.Empty).Trim();
                int colon = v.LastIndexOf(':');
                if (colon > 0 && int.TryParse(v.Substring(colon + 1), out int port))
                {
                    ServerIp = v.Substring(0, colon);
                    ServerPort = port;
                }
                else
                {
                    ServerIp = v;
                    ServerPort = 0;
                }
            }
        }

        /// <summary>
        ///     A ténylegesen használt URL minta: {0}=IP[:port], {1}=zoom, {2}=x, {3}=y.
        ///     Ha az INI-ben UrlFormat meg van adva, az felülírja a Protocol/TilePath/TileFormat alapján összeállítottat.
        /// </summary>
        public string EffectiveUrlFormat
        {
            get
            {
                if (!string.IsNullOrEmpty(UrlFormat))
                    return UrlFormat;

                string path = (TilePath ?? string.Empty).Trim().Trim('/');
                string ext = (TileFormat ?? "pbf").Trim().TrimStart('.');
                return Protocol + "://{0}" + (path.Length > 0 ? "/" + path : string.Empty) + "/{1}/{2}/{3}." + ext;
            }
        }

        #endregion

        #region címkeresés (geocoder) - csak erre a providerre vonatkozik

        /// <summary>
        ///     Címkeresés: HTTP GET erre a címre, {0}=keresett szöveg. Nominatim-kompatibilis JSON választ vár
        ///     ([{"lat":"..","lon":".."}, ...]). INI kulcs: GeocoderUrlFormat
        /// </summary>
        public string HFGeocoderUrlFormat { get; set; } = "http://localhost:537/search?q={0}&format=json";

        /// <summary>
        ///     INI kulcs: GeocoderDetailedUrlFormat
        /// </summary>
        public string HFGeocoderDetailedUrlFormat { get; set; } =
            "http://localhost:537/search?street={0}&city={1}&county={2}&state={3}&country={4}&postalcode={5}&format=json";

        /// <summary>
        ///     INI kulcs: ReverseGeocoderUrlFormat
        /// </summary>
        public string HFReverseGeocoderUrlFormat { get; set; } =
            "http://localhost:537/reverse?format=json&lat={0}&lon={1}&zoom=18&addressdetails=1";

        protected override string GeocoderUrl => HFGeocoderUrlFormat;
        protected override string GeocoderDetailedUrl => HFGeocoderDetailedUrlFormat;
        protected override string ReverseGeocoderUrl => HFReverseGeocoderUrlFormat;

        /// <summary>
        ///     A keresett szöveg az URL útvonalába kerül (pl. /settlement/{0}), ezért szabványos
        ///     URL-kódolás kell: "Szent Endre" → "Szent%20Endre", "Győr" → "Gy%C5%91r".
        /// </summary>
        protected override string EncodeGeocoderKeywords(string keywords)
        {
            // a SgxMapPanel a '#'-et előre %23-ra cseréli; visszaalakítjuk, hogy ne kódolódjon kétszer
            return Uri.EscapeDataString(keywords.Replace("%23", "#").Trim());
        }

        #endregion

        GMapProvider[] _overlays;

        public override GMapProvider[] Overlays
        {
            get
            {
                if (_overlays == null)
                {
                    _overlays = new GMapProvider[] { this };
                }

                return _overlays;
            }
        }

        /// <summary>
        ///     A vektoros csempék legnagyobb zoomszintje a szerveren (OpenMapTiles: 14).
        ///     Efölött a szülőcsempét töltjük le és nagyítva rajzoljuk ki. INI kulcs: MaxVectorZoom
        /// </summary>
        public int MaxVectorZoom { get; set; } = 14;

        /// <summary>
        ///     true, ha az URL vektoros (.pbf / .mvt) csempére mutat
        /// </summary>
        public bool IsVectorTileUrl
        {
            get
            {
                string u = EffectiveUrlFormat;
                int q = u.IndexOf('?');
                if (q >= 0) u = u.Substring(0, q);
                return u.EndsWith(".pbf", StringComparison.OrdinalIgnoreCase) ||
                       u.EndsWith(".mvt", StringComparison.OrdinalIgnoreCase);
            }
        }

        public override PureImage GetTileImage(GPoint pos, int zoom)
        {
            if (IsVectorTileUrl)
            {
                return GetVectorTileImage(pos, zoom);
            }

            string url = MakeTileImageUrl(pos, zoom, string.Empty);

            return GetTileImageUsingHttp(url);
        }

        /// <summary>
        ///     .pbf letöltése, kirajzolása PNG-be, majd PureImage-dzsé alakítása.
        ///     A PNG bájtok kerülnek a GMap gyorsítótárába is.
        /// </summary>
        PureImage GetVectorTileImage(GPoint pos, int zoom)
        {
            int overzoom = Math.Max(0, zoom - MaxVectorZoom);
            var src = new GPoint(pos.X >> overzoom, pos.Y >> overzoom);
            long subX = pos.X - (src.X << overzoom);
            long subY = pos.Y - (src.Y << overzoom);

            string url = MakeTileImageUrl(src, zoom - overzoom, string.Empty);
            var tile = GetParsedTile(url);

            byte[] png = VectorTileRenderer.RenderToPng(tile, zoom, overzoom, subX, subY, _visibleLayers, Style,
                pos.X, pos.Y);

            // publiclyVisible: true kell, mert a GMaps a gyorsítótárazáshoz Data.GetBuffer()-t hív,
            // ami a sima new MemoryStream(byte[]) esetén UnauthorizedAccessException-t dob
            var data = new MemoryStream(png, 0, png.Length, false, true);
            var ret = TileImageProxy.FromStream(data);
            if (ret != null)
            {
                data.Position = 0;
                ret.Data = data;
            }
            else
            {
                data.Dispose();
            }

            return ret;
        }

        protected override void InitializeWebRequest(WebRequest request)
        {
            base.InitializeWebRequest(request);

            if (!string.IsNullOrEmpty(YoursClientName))
            {
                request.Headers.Add("X-Yours-client", YoursClientName);
            }
        }

        #endregion

        string MakeTileImageUrl(GPoint pos, int zoom, string language)
        {
            return string.Format(EffectiveUrlFormat, ServerUrl, zoom, pos.X, pos.Y);
        }

        /// <summary>
        ///     Opcionális teljes URL minta; ha üres, a Protocol/ServerIp/ServerPort/TilePath/TileFormat alapján áll össze
        /// </summary>
        static public string UrlFormat
        {
            get;
            protected set;
        } = null;

        //static readonly string UrlFormat = "https://{0}.tile.openstreetmap.org/{1}/{2}/{3}.png";
        
        //static public string UrlFormat
        //{
            //get;
            //protected set;
        //} = "https://{0}.tile.openstreetmap.org/{1}/{2}/{3}.png";

        public void LoadParameters(string inifilename)
        {
            if (string.IsNullOrEmpty(inifilename))
            {
                return;
            }

            if (!File.Exists(inifilename))
            {
                return;
            }

            using (var reader = new StreamReader(inifilename))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line))
                        continue;
                    if (line.StartsWith("#", StringComparison.InvariantCultureIgnoreCase))
                        continue;

                    var ls = line.Split(new char[] {'='},2);
                    if (ls.Length > 1 && ls[0].Trim().StartsWith("CountryColor.", StringComparison.OrdinalIgnoreCase))
                    {
                        // CountryColor.HU=#F4E3C1  (ISO kód kétjegyű vagy háromjegyű)
                        string code = ls[0].Trim().Substring("CountryColor.".Length).Trim();
                        if (code.Length > 0 && HFsystemStyle.TryParseColor(ls[1], out var cc))
                            Style.CountryColors[code] = cc;
                        continue;
                    }

                    if (ls.Length > 1 && ls[0].Trim().StartsWith("Layer.", StringComparison.OrdinalIgnoreCase))
                    {
                        // Layer.StreetNames=0 / 1
                        string layerName = ls[0].Trim().Substring("Layer.".Length);
                        string v = ls[1].Trim();
                        if (Enum.TryParse(layerName, true, out HFsystemLayers layer) && layer != HFsystemLayers.None)
                        {
                            bool on = v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                                      v.Equals("igen", StringComparison.OrdinalIgnoreCase);
                            _visibleLayers = on ? _visibleLayers | layer : _visibleLayers & ~layer;
                        }
                        continue;
                    }

                    if (ls.Length > 1)
                    {
                        switch (ls[0].Trim())
                        {
                            case "ServerUrl":
                                if (!string.IsNullOrEmpty(ls[1].Trim()))
                                    ServerUrl = ls[1].Trim();
                                break;
                            case "Protocol":
                                if (!string.IsNullOrEmpty(ls[1].Trim()))
                                    Protocol = ls[1].Trim().ToLowerInvariant();
                                break;
                            case "ServerIp":
                                if (!string.IsNullOrEmpty(ls[1].Trim()))
                                    ServerIp = ls[1].Trim();
                                break;
                            case "ServerPort":
                                if (string.IsNullOrEmpty(ls[1].Trim()))
                                    ServerPort = 0;
                                else if (int.TryParse(ls[1].Trim(), out int port) && port >= 0 && port <= 65535)
                                    ServerPort = port;
                                break;
                            case "TilePath":
                                TilePath = ls[1].Trim();
                                break;
                            case "TileFormat":
                                if (!string.IsNullOrEmpty(ls[1].Trim()))
                                    TileFormat = ls[1].Trim();
                                break;
                            case "StartLatitude":
                                StartLatitude = ParseIniDouble(ls[1]);
                                break;
                            case "StartLongitude":
                                StartLongitude = ParseIniDouble(ls[1]);
                                break;
                            case "StartZoom":
                                StartZoom = ParseIniDouble(ls[1]);
                                break;
                            case "PbfDiskCache":
                                PbfDiskCache = ls[1].Trim() == "1" || ls[1].Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
                                break;
                            case "PbfDiskCacheDays":
                                if (int.TryParse(ls[1].Trim(), out int days) && days >= 0)
                                    PbfDiskCacheDays = days;
                                break;
                            case "PbfDiskCacheDir":
                                if (!string.IsNullOrEmpty(ls[1].Trim()))
                                    PbfDiskCacheDir = Environment.ExpandEnvironmentVariables(ls[1].Trim());
                                break;
                            case "CountryFillMaxZoom":
                                if (int.TryParse(ls[1].Trim(), out int cfz))
                                    Style.CountryFillMaxZoom = cfz;
                                break;
                            case "CountryBorderWidth":
                                var cbw = ParseIniDouble(ls[1]);
                                if (cbw.HasValue && cbw.Value >= 0)
                                    Style.CountryBorderWidth = (float)cbw.Value;
                                break;
                            case "RegionBorderWidth":
                                var rbw = ParseIniDouble(ls[1]);
                                if (rbw.HasValue && rbw.Value >= 0)
                                    Style.RegionBorderWidth = (float)rbw.Value;
                                break;
                            case "BorderColor":
                                if (HFsystemStyle.TryParseColor(ls[1], out var bc))
                                    Style.BorderColor = bc;
                                break;
                            case "MaxVectorZoom":
                                if (int.TryParse(ls[1].Trim(), out int mvz) && mvz >= 0)
                                    MaxVectorZoom = mvz;
                                break;
                            case "YoursClientName":
                                YoursClientName = ls[1].Trim();
                                break;
                            case "Name":
                                _name = ls[1].Trim();
                                break;
                            case "Copyright":
                                Copyright = ls[1].Trim();
                                break;
                            case "UrlFormat":
                                if (!string.IsNullOrEmpty(ls[1].Trim()))
                                    UrlFormat = ls[1].Trim();
                                break;
                            case "RefererUrl":
                                if (!string.IsNullOrEmpty(ls[1].Trim()))
                                RefererUrl = ls[1].Trim();
                            break;
                            case "ReverseGeocoderUrlFormat":
                                if (!string.IsNullOrEmpty(ls[1].Trim()))
                                    HFReverseGeocoderUrlFormat = ls[1].Trim();
                                break;
                            case "GeocoderUrlFormat":
                                if (!string.IsNullOrEmpty(ls[1].Trim()))
                                    HFGeocoderUrlFormat = ls[1].Trim();
                                break;
                            case "GeocoderDetailedUrlFormat":
                                if (!string.IsNullOrEmpty(ls[1].Trim()))
                                    HFGeocoderDetailedUrlFormat = ls[1].Trim();
                                break;
                        } /* switch */
                    }
                } /* while */
            } /* using */
        }/* LoadParameters */

    } /* class HFsystemMapProvider */

} /* namespace GMap.NET.MapProviders */
