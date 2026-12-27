namespace VzAiStudio.Core.Imaging;

/// <summary>基準線 JPEG（SOF0）解碼器。僅供二次開發讀取產線常見 JPG，不依賴 System.Drawing。</summary>
internal sealed class JpegReader
{
    private readonly byte[] _data;
    private int _pos;
    private int _width;
    private int _height;
    private readonly JpegComponent[] _comps = new JpegComponent[3];
    private int _compCount;
    private readonly HuffTable?[] _dc = new HuffTable?[4];
    private readonly HuffTable?[] _ac = new HuffTable?[4];
    private readonly int[][] _quant = new int[4][];
    private int _restartInterval;
    private int _bitBuf;
    private int _bitCount;
    private bool _gray;

    public JpegReader(byte[] data) => _data = data;

    public DecodedImage Decode()
    {
        if (_data.Length < 4 || _data[0] != 0xFF || _data[1] != 0xD8)
            throw new InvalidOperationException("不是有效的 JPEG。");
        _pos = 2;
        bool sawSof = false, sawSos = false;
        while (_pos < _data.Length)
        {
            byte marker = NextMarker();
            if (marker == 0xD9)
                break;
            if (marker == 0xDA)
            {
                if (!sawSof)
                    throw new InvalidOperationException("JPEG 缺少 SOF0 影像資訊。");
                ReadSos();
                sawSos = true;
                break;
            }

            int len = ReadU16();
            int end = _pos + len - 2;
            if (len < 2 || end > _data.Length)
                throw new InvalidOperationException("JPEG 區段長度無效。");
            switch (marker)
            {
                case 0xC0:
                    ReadSof();
                    sawSof = true;
                    break;
                case 0xC4:
                    ReadDht(end);
                    break;
                case 0xDB:
                    ReadDqt(end);
                    break;
                case 0xDD:
                    _restartInterval = ReadU16();
                    break;
                case 0xC2:
                    throw new InvalidOperationException("目前不支援漸進式 JPEG，請改存基準線 JPEG、PNG 或 BMP。");
            }

            _pos = end;
        }

        if (!sawSof || !sawSos)
            throw new InvalidOperationException("JPEG 缺少必要的 SOF／SOS 區段。");

        var rgb = RenderRgb();
        return new DecodedImage(_width, _height, _gray ? 1 : 3, rgb, _gray);
    }

    private byte[] RenderRgb()
    {
        var rgb = new byte[_width * _height * 3];
        var c0 = _comps[0];
        if (_compCount == 1)
        {
            _gray = true;
            for (int y = 0; y < _height; y++)
            for (int x = 0; x < _width; x++)
            {
                byte g = Sample(c0, x, y);
                int i = (y * _width + x) * 3;
                rgb[i] = g; rgb[i + 1] = g; rgb[i + 2] = g;
            }

            return rgb;
        }

        var c1 = _comps[1];
        var c2 = _comps[2];
        for (int y = 0; y < _height; y++)
        for (int x = 0; x < _width; x++)
        {
            int Y = Sample(c0, x, y);
            int Cb = Sample(c1, x, y) - 128;
            int Cr = Sample(c2, x, y) - 128;
            int r = Clamp(Y + (int)(1.402 * Cr));
            int g = Clamp(Y - (int)(0.344136 * Cb) - (int)(0.714136 * Cr));
            int b = Clamp(Y + (int)(1.772 * Cb));
            int i = (y * _width + x) * 3;
            rgb[i] = (byte)r; rgb[i + 1] = (byte)g; rgb[i + 2] = (byte)b;
        }

        return rgb;
    }

    private byte Sample(JpegComponent c, int x, int y)
    {
        int sx = x * c.H / MaxH();
        int sy = y * c.V / MaxV();
        sx = Math.Clamp(sx, 0, c.PlaneWidth - 1);
        sy = Math.Clamp(sy, 0, c.PlaneHeight - 1);
        return c.Plane[sy * c.PlaneWidth + sx];
    }

    private int MaxH() => _comps.Take(_compCount).Max(c => c.H);
    private int MaxV() => _comps.Take(_compCount).Max(c => c.V);

    private void ReadSof()
    {
        int precision = _data[_pos++];
        if (precision != 8)
            throw new InvalidOperationException("目前僅支援 8 位元 JPEG。");
        _height = ReadU16();
        _width = ReadU16();
        _compCount = _data[_pos++];
        if (_width <= 0 || _height <= 0 || _compCount is not (1 or 3))
            throw new InvalidOperationException("JPEG 寬高或元件數無效。");
        for (int i = 0; i < _compCount; i++)
        {
            int id = _data[_pos++];
            int hv = _data[_pos++];
            int q = _data[_pos++];
            _comps[i] = new JpegComponent
            {
                Id = id,
                H = hv >> 4,
                V = hv & 0x0F,
                QuantId = q
            };
            if (_comps[i].H <= 0 || _comps[i].V <= 0)
                throw new InvalidOperationException("JPEG 取樣因子無效。");
        }
    }

    private void ReadDqt(int end)
    {
        while (_pos < end)
        {
            int info = _data[_pos++];
            int id = info & 0x0F;
            bool sixteen = (info >> 4) != 0;
            var table = new int[64];
            for (int i = 0; i < 64; i++)
                table[ZigZag[i]] = sixteen ? ReadU16() : _data[_pos++];
            _quant[id] = table;
        }
    }

    private void ReadDht(int end)
    {
        while (_pos < end)
        {
            int info = _data[_pos++];
            bool ac = (info >> 4) != 0;
            int id = info & 0x0F;
            var counts = new int[16];
            int total = 0;
            for (int i = 0; i < 16; i++)
            {
                counts[i] = _data[_pos++];
                total += counts[i];
            }

            var symbols = new byte[total];
            for (int i = 0; i < total; i++)
                symbols[i] = _data[_pos++];
            var table = HuffTable.Build(counts, symbols);
            if (ac) _ac[id] = table;
            else _dc[id] = table;
        }
    }

    private void ReadSos()
    {
        int ns = _data[_pos++];
        if (ns != _compCount)
            throw new InvalidOperationException("JPEG SOS 元件數與 SOF 不一致。");
        for (int i = 0; i < ns; i++)
        {
            int id = _data[_pos++];
            int tdta = _data[_pos++];
            var comp = _comps.Take(_compCount).First(c => c.Id == id);
            comp.Dc = _dc[tdta >> 4] ?? throw new InvalidOperationException("JPEG 缺少 DC Huffman 表。");
            comp.Ac = _ac[tdta & 0x0F] ?? throw new InvalidOperationException("JPEG 缺少 AC Huffman 表。");
            comp.Quant = _quant[comp.QuantId] ?? throw new InvalidOperationException("JPEG 缺少量化表。");
        }

        _pos += 3; // Ss, Se, AhAl
        DecodeScan();
    }

    private void DecodeScan()
    {
        int maxH = MaxH(), maxV = MaxV();
        int mcuW = 8 * maxH, mcuH = 8 * maxV;
        int mcusX = (_width + mcuW - 1) / mcuW;
        int mcusY = (_height + mcuH - 1) / mcuH;
        foreach (var c in _comps.Take(_compCount))
        {
            c.PlaneWidth = mcusX * c.H * 8;
            c.PlaneHeight = mcusY * c.V * 8;
            c.Plane = new byte[c.PlaneWidth * c.PlaneHeight];
        }

        int restart = 0;
        for (int my = 0; my < mcusY; my++)
        for (int mx = 0; mx < mcusX; mx++)
        {
            if (_restartInterval > 0 && restart == _restartInterval)
            {
                AlignRestart();
                foreach (var c in _comps.Take(_compCount))
                    c.Pred = 0;
                restart = 0;
            }

            foreach (var c in _comps.Take(_compCount))
            {
                for (int v = 0; v < c.V; v++)
                for (int h = 0; h < c.H; h++)
                    DecodeBlock(c, (mx * c.H + h) * 8, (my * c.V + v) * 8);
            }

            restart++;
        }
    }

    private void DecodeBlock(JpegComponent c, int originX, int originY)
    {
        var block = new int[64];
        int t = DecodeHuff(c.Dc!);
        int diff = t == 0 ? 0 : Receive(t);
        c.Pred += diff;
        block[0] = c.Pred * c.Quant![0];
        int k = 1;
        while (k < 64)
        {
            int rs = DecodeHuff(c.Ac!);
            int r = rs >> 4;
            int s = rs & 0x0F;
            if (s == 0)
            {
                if (r != 15)
                    break;
                k += 16;
                continue;
            }

            k += r;
            if (k > 63)
                break;
            int ac = Receive(s);
            int zz = ZigZag[k];
            block[zz] = ac * c.Quant[zz];
            k++;
        }

        Idct(block);
        for (int y = 0; y < 8; y++)
        for (int x = 0; x < 8; x++)
        {
            int v = Clamp(block[y * 8 + x] + 128);
            int px = originX + x;
            int py = originY + y;
            if ((uint)px < (uint)c.PlaneWidth && (uint)py < (uint)c.PlaneHeight)
                c.Plane[py * c.PlaneWidth + px] = (byte)v;
        }
    }

    private static void Idct(int[] block)
    {
        var tmp = new double[64];
        for (int y = 0; y < 8; y++)
        for (int x = 0; x < 8; x++)
        {
            double sum = 0;
            for (int u = 0; u < 8; u++)
            {
                double cu = u == 0 ? 0.7071067811865476 : 1;
                sum += cu * block[y * 8 + u] * Math.Cos((2 * x + 1) * u * Math.PI / 16.0);
            }

            tmp[y * 8 + x] = sum;
        }

        for (int x = 0; x < 8; x++)
        for (int y = 0; y < 8; y++)
        {
            double sum = 0;
            for (int v = 0; v < 8; v++)
            {
                double cv = v == 0 ? 0.7071067811865476 : 1;
                sum += cv * tmp[v * 8 + x] * Math.Cos((2 * y + 1) * v * Math.PI / 16.0);
            }

            block[y * 8 + x] = (int)Math.Round(sum / 4.0);
        }
    }

    private int DecodeHuff(HuffTable table)
    {
        int code = 0;
        for (int len = 1; len <= 16; len++)
        {
            code = (code << 1) | ReadBit();
            if (table.TryLookup(len, code, out int symbol))
                return symbol;
        }

        throw new InvalidOperationException("JPEG Huffman 解碼失敗。");
    }

    private int Receive(int n)
    {
        int v = 0;
        for (int i = 0; i < n; i++)
            v = (v << 1) | ReadBit();
        int vt = 1 << (n - 1);
        return v < vt ? v - ((1 << n) - 1) : v;
    }

    private int ReadBit()
    {
        if (_bitCount == 0)
        {
            if (_pos >= _data.Length)
                throw new InvalidOperationException("JPEG 熵編碼資料不足。");
            int b = _data[_pos++];
            if (b == 0xFF)
            {
                int next = _pos < _data.Length ? _data[_pos++] : 0;
                if (next == 0x00)
                    b = 0xFF;
                else if (next >= 0xD0 && next <= 0xD7)
                {
                    _bitBuf = 0;
                    _bitCount = 0;
                    return ReadBit();
                }
                else
                    throw new InvalidOperationException("JPEG 掃描資料遇到未預期標記。");
            }

            _bitBuf = b;
            _bitCount = 8;
        }

        _bitCount--;
        return (_bitBuf >> _bitCount) & 1;
    }

    private void AlignRestart()
    {
        _bitCount = 0;
        while (_pos + 1 < _data.Length)
        {
            if (_data[_pos] == 0xFF && _data[_pos + 1] >= 0xD0 && _data[_pos + 1] <= 0xD7)
            {
                _pos += 2;
                return;
            }

            _pos++;
        }
    }

    private byte NextMarker()
    {
        while (_pos < _data.Length && _data[_pos] != 0xFF)
            _pos++;
        while (_pos < _data.Length && _data[_pos] == 0xFF)
            _pos++;
        if (_pos >= _data.Length)
            throw new InvalidOperationException("JPEG 找不到下一個標記。");
        return _data[_pos++];
    }

    private int ReadU16()
    {
        int v = (_data[_pos] << 8) | _data[_pos + 1];
        _pos += 2;
        return v;
    }

    private static int Clamp(int v) => v < 0 ? 0 : v > 255 ? 255 : v;

    private static readonly int[] ZigZag =
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5,
        12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51,
        58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63
    ];

    private sealed class JpegComponent
    {
        public int Id;
        public int H;
        public int V;
        public int QuantId;
        public int[]? Quant;
        public HuffTable? Dc;
        public HuffTable? Ac;
        public int Pred;
        public byte[] Plane = [];
        public int PlaneWidth;
        public int PlaneHeight;
    }

    private sealed class HuffTable
    {
        private readonly Dictionary<(int Len, int Code), int> _map = new();

        public static HuffTable Build(int[] counts, byte[] symbols)
        {
            var table = new HuffTable();
            int code = 0, k = 0;
            for (int len = 1; len <= 16; len++)
            {
                for (int i = 0; i < counts[len - 1]; i++)
                    table._map[(len, code++)] = symbols[k++];
                code <<= 1;
            }

            return table;
        }

        public bool TryLookup(int len, int code, out int symbol) => _map.TryGetValue((len, code), out symbol);
    }
}
