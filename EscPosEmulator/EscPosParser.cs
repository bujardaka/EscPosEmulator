using QRCoder;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace EscPosEmulator
{
    public enum EmulatorPaperSize
    {
        Mm58,
        Mm80
    }

    public class PrinterHardwareState
    {
        public bool IsOnline { get; set; } = true;
        public bool CoverOpen { get; set; } = false;
        public bool PaperOut { get; set; } = false;
        public bool PaperNearEnd { get; set; } = false;
        public bool DrawerOpen { get; set; } = false;
    }

    public class EscPosParser
    {
        private static readonly FontFamily ReceiptFontFamily = new("Consolas, Courier New");

        private readonly FlowDocument _document;
        private readonly PrinterHardwareState _hwState;
        private readonly Action<byte[]> _sendResponse;
        private readonly Action<string> _logEvent;

        private Paragraph _currentParagraph = null!;
        private readonly List<byte> _textBuffer = new();

        // Formatting State
        private bool _isBold;
        private bool _isUnderline;
        private bool _isInverted;
        private TextAlignment _alignment;
        private int _scaleX = 1;
        private int _scaleY = 1;
        private double _baseFontSize = 12.0;
        private double _lineSpacing = 1.25;
        private Encoding _currentEncoding;

        // Paper / Layout State
        private EmulatorPaperSize _paperSize = EmulatorPaperSize.Mm80;
        private int _charsPerLine = 42;
        private int _cutLineChars = 42;

        // QR Code Buffer State (GS ( k)
        private readonly List<byte> _qrBuffer = new();
        private int _qrModuleSize = 5;
        private QRCodeGenerator.ECCLevel _qrEccLevel = QRCodeGenerator.ECCLevel.M;

        public EscPosParser(
            FlowDocument document,
            PrinterHardwareState hwState,
            Action<byte[]> sendResponse,
            Action<string> logEvent)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            _document = document;
            _document.FontFamily = ReceiptFontFamily;
            _hwState = hwState;
            _sendResponse = sendResponse;
            _logEvent = logEvent;
            _currentEncoding = Encoding.GetEncoding(437);

            ResetState();
            SetPaperSize(EmulatorPaperSize.Mm80);
            StartNewParagraph();
        }

        public void SetPaperWidth(double pageWidth, double horizontalMargin = 16)
        {
            double clampedWidth = Math.Max(160, pageWidth);
            double clampedMargin = Math.Clamp(horizontalMargin, 0, clampedWidth / 4);

            if (clampedWidth <= 280)
            {
                _paperSize = EmulatorPaperSize.Mm58;
                _charsPerLine = 32;
                _baseFontSize = 10.5;
                _cutLineChars = 32;
            }
            else
            {
                _paperSize = EmulatorPaperSize.Mm80;
                _charsPerLine = 42;
                _baseFontSize = 12.0;
                _cutLineChars = 42;
            }

            double contentWidth = MeasureMonospaceWidth(_charsPerLine, _baseFontSize);
            double syncedPageWidth = Math.Max(clampedWidth, contentWidth + clampedMargin * 2);

            _document.FontFamily = ReceiptFontFamily;
            _document.FontSize = _baseFontSize;
            _document.PageWidth = syncedPageWidth;
            _document.PagePadding = new Thickness(clampedMargin, 8, clampedMargin, 8);

            if (_currentParagraph != null)
            {
                _currentParagraph.FontFamily = ReceiptFontFamily;
                _currentParagraph.FontSize = _baseFontSize;
                _currentParagraph.LineHeight = _baseFontSize * _scaleY * _lineSpacing;
            }
        }

        public void SetPaperSize(EmulatorPaperSize paperSize)
        {
            _paperSize = paperSize;
            if (paperSize == EmulatorPaperSize.Mm58)
            {
                _charsPerLine = 32;
                _baseFontSize = 10.5;
                _cutLineChars = 32;
                SetPaperWidth(MeasureMonospaceWidth(32, 10.5) + 32, 16);
            }
            else
            {
                _charsPerLine = 42;
                _baseFontSize = 12.0;
                _cutLineChars = 42;
                SetPaperWidth(MeasureMonospaceWidth(42, 12.0) + 32, 16);
            }
        }

        private static double MeasureMonospaceWidth(int charsPerLine, double fontSize)
        {
            var typeface = new Typeface(
                ReceiptFontFamily,
                FontStyles.Normal,
                FontWeights.Normal,
                FontStretches.Normal);

            var sample = new string('M', Math.Max(1, charsPerLine));
            var formatted = new FormattedText(
                sample,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                typeface,
                fontSize,
                Brushes.Black,
                1.0);

            return Math.Ceiling(formatted.WidthIncludingTrailingWhitespace);
        }

        public void ResetState()
        {
            _isBold = false;
            _isUnderline = false;
            _isInverted = false;
            _alignment = TextAlignment.Left;
            _scaleX = 1;
            _scaleY = 1;
            _lineSpacing = 1.25;
            _currentEncoding = Encoding.GetEncoding(437);
            _qrBuffer.Clear();
            _qrModuleSize = 5;
            _qrEccLevel = QRCodeGenerator.ECCLevel.M;
        }

        public void ClearDocument()
        {
            _document.Blocks.Clear();
            _textBuffer.Clear();
            ResetState();
            StartNewParagraph();
        }

        private void StartNewParagraph()
        {
            _currentParagraph = new Paragraph
            {
                FontFamily = ReceiptFontFamily,
                FontSize = _baseFontSize,
                TextAlignment = _alignment,
                Margin = new Thickness(0),
                LineHeight = _baseFontSize * _scaleY * _lineSpacing
            };
            _document.Blocks.Add(_currentParagraph);
        }

        private void FlushText()
        {
            if (_textBuffer.Count == 0) return;

            string text = _currentEncoding.GetString(_textBuffer.ToArray());
            _textBuffer.Clear();

            if (_alignment == TextAlignment.Center)
                text = text.Trim();

            // Non-uniform scaling (e.g., Double Width only or Double Height only)
            if (_scaleX != _scaleY)
            {
                var tb = new TextBlock
                {
                    Text = text,
                    FontFamily = ReceiptFontFamily,
                    FontSize = _baseFontSize,
                    FontWeight = _isBold ? FontWeights.Bold : FontWeights.Normal,
                    TextDecorations = _isUnderline ? TextDecorations.Underline : null,
                    Foreground = _isInverted ? Brushes.White : Brushes.Black,
                    Background = _isInverted ? Brushes.Black : Brushes.Transparent,
                    LayoutTransform = new ScaleTransform(_scaleX, _scaleY)
                };
                _currentParagraph.Inlines.Add(new InlineUIContainer(tb) { BaselineAlignment = BaselineAlignment.Bottom });
            }
            else
            {
                var run = new Run(text)
                {
                    FontFamily = ReceiptFontFamily,
                    FontWeight = _isBold ? FontWeights.Bold : FontWeights.Normal,
                    TextDecorations = _isUnderline ? TextDecorations.Underline : null,
                    Foreground = _isInverted ? Brushes.White : Brushes.Black,
                    Background = _isInverted ? Brushes.Black : Brushes.Transparent,
                    FontSize = _baseFontSize * _scaleX
                };
                _currentParagraph.Inlines.Add(run);
            }
        }

        public void Parse(byte[] data)
        {
            for (int i = 0; i < data.Length; i++)
            {
                byte b = data[i];

                switch (b)
                {
                    case 0x0A: // LF
                        FlushText();
                        StartNewParagraph();
                        break;

                    case 0x0D: // CR
                        break;

                    case 0x09: // HT (Horizontal Tab)
                        for (int t = 0; t < 4; t++) _textBuffer.Add((byte)' ');
                        break;

                    case 0x10: // DLE (Real-time commands)
                        if (i + 2 < data.Length && data[i + 1] == 0x04)
                        {
                            byte n = data[i + 2];
                            i += 2;
                            HandleRealTimeStatus(n);
                        }
                        break;

                    case 0x1B: // ESC
                        FlushText();
                        if (i + 1 < data.Length)
                        {
                            byte cmd = data[++i];
                            HandleEscCommand(cmd, data, ref i);
                        }
                        break;

                    case 0x1D: // GS
                        FlushText();
                        if (i + 1 < data.Length)
                        {
                            byte cmd = data[++i];
                            HandleGsCommand(cmd, data, ref i);
                        }
                        break;

                    default:
                        if (b >= 0x20)
                        {
                            _textBuffer.Add(b);
                        }
                        break;
                }
            }
            FlushText();
        }

        private void HandleRealTimeStatus(byte n)
        {
            byte status = 0x12;

            switch (n)
            {
                case 1:
                    if (!_hwState.IsOnline) status |= 0x08;
                    if (_hwState.DrawerOpen) status |= 0x04;
                    break;
                case 2:
                    if (_hwState.CoverOpen) status |= 0x04;
                    if (_hwState.PaperOut) status |= 0x20;
                    break;
                case 4:
                    status = 0x12;
                    if (_hwState.PaperNearEnd) status |= 0x0C;
                    if (_hwState.PaperOut) status |= 0x60;
                    break;
            }

            _sendResponse(new[] { status });
            _logEvent($"[DLE EOT {n}] Replied with status 0x{status:X2}");
        }

        private void HandleEscCommand(byte cmd, byte[] data, ref int i)
        {
            switch (cmd)
            {
                case 0x40: // ESC @ (Initialize)
                    ResetState();
                    _logEvent("[ESC @] Printer Initialized");
                    break;

                case 0x45: // ESC E n (Bold)
                    if (i + 1 < data.Length)
                        _isBold = (data[++i] & 1) == 1;
                    break;

                case 0x2D: // ESC - n (Underline)
                    if (i + 1 < data.Length)
                        _isUnderline = data[++i] > 0;
                    break;

                case 0x33: // ESC 3 n (Set line spacing)
                    if (i + 1 < data.Length)
                    {
                        byte n = data[++i];
                        _lineSpacing = Math.Max(0.8, n / 24.0);
                    }
                    break;

                case 0x32: // ESC 2 (Default line spacing)
                    _lineSpacing = 1.25;
                    break;

                case 0x61: // ESC a n (Justification)
                    if (i + 1 < data.Length)
                    {
                        byte align = data[++i];
                        _alignment = align switch
                        {
                            1 or 49 => TextAlignment.Center,
                            2 or 50 => TextAlignment.Right,
                            _ => TextAlignment.Left
                        };
                        if (_currentParagraph != null)
                            _currentParagraph.TextAlignment = _alignment;
                    }
                    break;

                case 0x64: // ESC d n (Feed n lines)
                    if (i + 1 < data.Length)
                    {
                        int lines = data[++i];
                        for (int l = 0; l < lines; l++) StartNewParagraph();
                    }
                    break;

                case 0x70: // ESC p m t1 t2 (Cash Drawer)
                    if (i + 3 < data.Length)
                    {
                        byte pin = data[i + 1];
                        i += 3;
                        _hwState.DrawerOpen = true;
                        _logEvent($"[ESC p] Cash Drawer Kick (Pin {pin})");
                        DrawBadge($"[ CASH DRAWER KICKED - PIN {pin} ]", Brushes.DarkOrange);
                    }
                    break;

                case 0x74: // ESC t n (Code Page)
                    if (i + 1 < data.Length)
                    {
                        byte cp = data[++i];
                        _currentEncoding = cp switch
                        {
                            0 => Encoding.GetEncoding(437),
                            2 => Encoding.GetEncoding(850),
                            16 => Encoding.GetEncoding(1252),
                            _ => Encoding.GetEncoding(437)
                        };
                        _logEvent($"[ESC t] Code Page set to {cp} ({_currentEncoding.WebName})");
                    }
                    break;

                case 0x2A: // ESC * m nL nH d1...dk (Legacy Bit Image)
                    HandleEscStarBitImage(data, ref i);
                    break;
            }
        }

        private void HandleEscStarBitImage(byte[] data, ref int i)
        {
            if (i + 3 >= data.Length) return;
            byte m = data[++i];
            int nL = data[++i];
            int nH = data[++i];
            int width = nL + (nH * 256);

            bool is24Dot = (m == 32 || m == 33);
            int bytesPerCol = is24Dot ? 3 : 1;
            int height = is24Dot ? 24 : 8;
            int totalBytes = width * bytesPerCol;

            if (i + totalBytes >= data.Length) return;

            var bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
            byte[] pixels = new byte[width * height * 4];
            for (int p = 0; p < pixels.Length; p++) pixels[p] = 255;

            for (int x = 0; x < width; x++)
            {
                for (int bIdx = 0; bIdx < bytesPerCol; bIdx++)
                {
                    byte colByte = data[++i];
                    for (int bit = 0; bit < 8; bit++)
                    {
                        int y = (bIdx * 8) + bit;
                        bool isBlack = ((colByte >> (7 - bit)) & 1) == 1;
                        if (isBlack)
                        {
                            int idx = (y * width + x) * 4;
                            pixels[idx] = 0;
                            pixels[idx + 1] = 0;
                            pixels[idx + 2] = 0;
                            pixels[idx + 3] = 255;
                        }
                    }
                }
            }

            bitmap.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);

            int scaleX = (m == 0 || m == 32) ? 2 : 1;
            EmbedBitmap(bitmap, width * scaleX, height);
            _logEvent($"[ESC *] Rendered Bit Image ({width * scaleX}x{height} px, m={m})");
        }

        private void HandleGsCommand(byte cmd, byte[] data, ref int i)
        {
            switch (cmd)
            {
                case 0x21: // GS ! n (Character Size)
                    if (i + 1 < data.Length)
                    {
                        byte size = data[++i];
                        _scaleX = ((size >> 4) & 0x07) + 1;
                        _scaleY = (size & 0x07) + 1;
                        _currentParagraph.LineHeight = _baseFontSize * _scaleY * _lineSpacing;
                    }
                    break;

                case 0x42: // GS B n (Inverted White/Black)
                    if (i + 1 < data.Length)
                        _isInverted = (data[++i] & 1) == 1;
                    break;

                case 0x56: // GS V m (Cut Paper)
                    if (i + 1 < data.Length)
                    {
                        byte m = data[++i];
                        if (m == 65 || m == 66) i++;
                        DrawCutLine();
                        _logEvent("[GS V] Paper Cut");
                    }
                    break;

                case 0x76: // GS v 0 m xL xH yL yH d1...dk (Raster Bit Image)
                    if (i + 6 < data.Length && data[i + 1] == 0x30)
                    {
                        byte mode = data[i + 2];
                        int xBytes = data[i + 3] + (data[i + 4] * 256);
                        int yLines = data[i + 5] + (data[i + 6] * 256);
                        i += 6;

                        int totalBytes = xBytes * yLines;
                        if (i + totalBytes < data.Length)
                        {
                            byte[] imgData = new byte[totalBytes];
                            Array.Copy(data, i + 1, imgData, 0, totalBytes);
                            i += totalBytes;

                            int scaleX = (mode == 1 || mode == 3) ? 2 : 1;
                            int scaleY = (mode == 2 || mode == 3) ? 2 : 1;

                            RenderRasterImage(imgData, xBytes, yLines, scaleX, scaleY);
                            _logEvent($"[GS v 0] Rendered Raster Image ({xBytes * 8 * scaleX}x{yLines * scaleY} px, m={mode})");
                        }
                    }
                    break;

                case 0x6B: // GS k (1D Barcode)
                    HandleBarcode(data, ref i);
                    break;

                case 0x28: // GS ( k (2D QR Code)
                    HandleGsParenK(data, ref i);
                    break;
            }
        }

        private double GetMaxContentWidth(double fallbackWidth)
        {
            double docWidth = _document.PageWidth;
            if (docWidth <= 0 || double.IsInfinity(docWidth))
                return fallbackWidth;

            double horizontalPadding = _document.PagePadding.Left + _document.PagePadding.Right;
            return Math.Max(64, docWidth - horizontalPadding);
        }

        private void RenderRasterImage(byte[] rasterBytes, int widthBytes, int height, int scaleX = 1, int scaleY = 1)
        {
            int widthPx = widthBytes * 8;
            if (widthPx == 0 || height == 0) return;

            var bitmap = new WriteableBitmap(widthPx, height, 96, 96, PixelFormats.Bgra32, null);
            byte[] pixels = new byte[widthPx * height * 4];

            for (int y = 0; y < height; y++)
            {
                for (int xByte = 0; xByte < widthBytes; xByte++)
                {
                    byte b = rasterBytes[y * widthBytes + xByte];
                    for (int bit = 0; bit < 8; bit++)
                    {
                        int x = xByte * 8 + bit;
                        bool isBlack = ((b >> (7 - bit)) & 1) == 1;
                        int idx = (y * widthPx + x) * 4;

                        byte val = isBlack ? (byte)0 : (byte)255;
                        pixels[idx] = val;
                        pixels[idx + 1] = val;
                        pixels[idx + 2] = val;
                        pixels[idx + 3] = 255;
                    }
                }
            }

            bitmap.WritePixels(new Int32Rect(0, 0, widthPx, height), pixels, widthPx * 4, 0);
            EmbedBitmap(bitmap, widthPx * scaleX, height * scaleY);
        }

        private void EmbedBitmap(BitmapSource bitmap, double? targetWidth = null, double? targetHeight = null)
        {
            double rawW = targetWidth ?? bitmap.PixelWidth;
            double rawH = targetHeight ?? bitmap.PixelHeight;

            double maxAllowedWidth = GetMaxContentWidth(_paperSize == EmulatorPaperSize.Mm58 ? 224 : 352);
            double scale = rawW > maxAllowedWidth ? maxAllowedWidth / rawW : 1.0;

            var img = new Image
            {
                Source = bitmap,
                Width = rawW * scale,
                Height = rawH * scale,
                Stretch = Stretch.Fill,
                SnapsToDevicePixels = true,
                UseLayoutRounding = true,
                HorizontalAlignment = _alignment switch
                {
                    TextAlignment.Center => HorizontalAlignment.Center,
                    TextAlignment.Right => HorizontalAlignment.Right,
                    _ => HorizontalAlignment.Left
                }
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.NearestNeighbor);

            var container = new BlockUIContainer(img)
            {
                Margin = new Thickness(0, 2, 0, 2),
                TextAlignment = _alignment
            };

            _document.Blocks.Add(container);
            StartNewParagraph();
        }

        private void HandleBarcode(byte[] data, ref int i)
        {
            if (i + 1 >= data.Length) return;
            byte m = data[++i];
            string barcodeData = "";

            if (m <= 6)
            {
                var sb = new StringBuilder();
                while (i + 1 < data.Length && data[++i] != 0x00)
                {
                    sb.Append((char)data[i]);
                }
                barcodeData = sb.ToString();
            }
            else if (m >= 65 && m <= 73 && i + 1 < data.Length)
            {
                int len = data[++i];
                if (i + len < data.Length)
                {
                    barcodeData = Encoding.ASCII.GetString(data, i + 1, len);
                    i += len;
                }
            }

            if (!string.IsNullOrEmpty(barcodeData))
            {
                DrawVisualBarcode(barcodeData, $"TYPE {m}");
                _logEvent($"[GS k] Barcode Rendered: {barcodeData}");
            }
        }

        private void HandleGsParenK(byte[] data, ref int i)
        {
            if (i + 5 >= data.Length || data[i + 1] != 0x6B) return;

            int pL = data[i + 2];
            int pH = data[i + 3];
            int length = pL + (pH * 256);

            if (length < 2 || i + 3 + length >= data.Length) return;

            byte cn = data[i + 4];
            byte fn = data[i + 5];

            if (cn == 49) // QR Code
            {
                switch (fn)
                {
                    case 67: // Module size (1..16)
                        if (length >= 3) _qrModuleSize = Math.Clamp((int)data[i + 6], 2, 12);
                        break;

                    case 69: // Error correction level (48=L, 49=M, 50=Q, 51=H)
                        if (length >= 3)
                        {
                            _qrEccLevel = data[i + 6] switch
                            {
                                48 => QRCodeGenerator.ECCLevel.L,
                                50 => QRCodeGenerator.ECCLevel.Q,
                                51 => QRCodeGenerator.ECCLevel.H,
                                _ => QRCodeGenerator.ECCLevel.M
                            };
                        }
                        break;

                    case 80: // Store data in symbol storage area (after cn, fn, m)
                        _qrBuffer.Clear();
                        int dataStart = i + 7;
                        int dataEnd = Math.Min(data.Length, i + 4 + length);
                        for (int k = dataStart; k < dataEnd; k++)
                            _qrBuffer.Add(data[k]);
                        break;

                    case 81: // Print the QR code
                        string qrText = Encoding.UTF8.GetString(_qrBuffer.ToArray());
                        if (string.IsNullOrEmpty(qrText))
                        {
                            _logEvent("[GS ( k] Print requested with empty QR buffer");
                        }
                        else
                        {
                            DrawRealQrCode(qrText);
                            _logEvent($"[GS ( k] Scannable QR Code Printed: {qrText}");
                        }
                        break;
                }
            }

            i += 3 + length;
        }

        private void DrawRealQrCode(string content)
        {
            if (string.IsNullOrEmpty(content)) return;

            using var qrGenerator = new QRCodeGenerator();
            using var qrCodeData = qrGenerator.CreateQrCode(content, _qrEccLevel);

            int moduleCount = qrCodeData.ModuleMatrix.Count;
            int pxPerModule = Math.Max(3, _qrModuleSize);
            int size = moduleCount * pxPerModule;

            var bitmap = new WriteableBitmap(size, size, 96, 96, PixelFormats.Bgra32, null);
            byte[] pixels = new byte[size * size * 4];

            for (int row = 0; row < moduleCount; row++)
            {
                var rowData = qrCodeData.ModuleMatrix[row];
                for (int col = 0; col < moduleCount; col++)
                {
                    byte val = rowData[col] ? (byte)0 : (byte)255;
                    for (int dy = 0; dy < pxPerModule; dy++)
                    {
                        for (int dx = 0; dx < pxPerModule; dx++)
                        {
                            int y = row * pxPerModule + dy;
                            int x = col * pxPerModule + dx;
                            int idx = (y * size + x) * 4;
                            pixels[idx] = val;
                            pixels[idx + 1] = val;
                            pixels[idx + 2] = val;
                            pixels[idx + 3] = 255;
                        }
                    }
                }
            }

            bitmap.WritePixels(new Int32Rect(0, 0, size, size), pixels, size * 4, 0);

            double maxQrWidth = GetMaxContentWidth(_paperSize == EmulatorPaperSize.Mm58 ? 192 : 220);
            double displaySize = Math.Min(size, Math.Min(_paperSize == EmulatorPaperSize.Mm58 ? 192 : 220, maxQrWidth));

            var img = new Image
            {
                Source = bitmap,
                Width = displaySize,
                Height = displaySize,
                HorizontalAlignment = _alignment switch
                {
                    TextAlignment.Center => HorizontalAlignment.Center,
                    TextAlignment.Right => HorizontalAlignment.Right,
                    _ => HorizontalAlignment.Left
                }
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.NearestNeighbor);

            _document.Blocks.Add(new BlockUIContainer(img) { Margin = new Thickness(0, 6, 0, 6) });
            StartNewParagraph();
        }

        private void DrawVisualBarcode(string value, string typeLabel)
        {
            var stack = new StackPanel
            {
                HorizontalAlignment = _alignment switch
                {
                    TextAlignment.Center => HorizontalAlignment.Center,
                    TextAlignment.Right => HorizontalAlignment.Right,
                    _ => HorizontalAlignment.Left
                },
                Margin = new Thickness(0, 6, 0, 6)
            };

            var canvas = new Canvas { Height = 45, Width = Math.Max(140, value.Length * 12) };
            double x = 0;
            foreach (char c in value)
            {
                int pattern = c % 4;
                double w1 = pattern == 0 ? 3 : 1.5;
                double w2 = pattern == 1 ? 3 : 1.5;

                var rect = new System.Windows.Shapes.Rectangle
                {
                    Width = w1,
                    Height = 45,
                    Fill = Brushes.Black
                };
                Canvas.SetLeft(rect, x);
                canvas.Children.Add(rect);
                x += w1 + w2 + 1.5;
            }
            canvas.Width = x;

            stack.Children.Add(canvas);
            stack.Children.Add(new TextBlock
            {
                Text = $"{value} ({typeLabel})",
                FontSize = 10,
                HorizontalAlignment = HorizontalAlignment.Center,
                FontFamily = ReceiptFontFamily
            });

            _document.Blocks.Add(new BlockUIContainer(stack));
            StartNewParagraph();
        }

        private void DrawBadge(string text, Brush color)
        {
            var p = new Paragraph(new Run(text) { FontFamily = ReceiptFontFamily })
            {
                FontFamily = ReceiptFontFamily,
                TextAlignment = TextAlignment.Center,
                Foreground = color,
                FontSize = 10,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 4, 0, 4)
            };
            _document.Blocks.Add(p);
            StartNewParagraph();
        }

        private void DrawCutLine()
        {
            var cut = new Paragraph(new Run(new string('-', _cutLineChars)) { FontFamily = ReceiptFontFamily })
            {
                FontFamily = ReceiptFontFamily,
                TextAlignment = TextAlignment.Center,
                Foreground = Brushes.Gray,
                Margin = new Thickness(0, 12, 0, 12),
                FontSize = 10
            };
            _document.Blocks.Add(cut);
            StartNewParagraph();
        }
    }
}