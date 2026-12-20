using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace EscPosEmulator
{
    public partial class MainWindow : Window
    {
        private TcpListener? _tcpListener;
        private CancellationTokenSource? _cts;
        private NetworkStream? _activeStream;
        private readonly PrinterHardwareState _hwState = new();
        private EscPosParser _parser = null!;

        public MainWindow()
        {
            InitializeComponent();
            InitializeParser();
        }

        private void InitializeParser()
        {
            _parser = new EscPosParser(
                ReceiptDocument,
                _hwState,
                SendResponseBytes,
                AppendLog);
        }

        private void SendResponseBytes(byte[] response)
        {
            try
            {
                if (_activeStream != null && _activeStream.CanWrite)
                {
                    _activeStream.Write(response, 0, response.Length);
                    _activeStream.Flush();
                }
            }
            catch (Exception ex)
            {
                AppendLog($"Failed to send status response: {ex.Message}");
            }
        }

        private void AppendLog(string message)
        {
            Dispatcher.Invoke(() =>
            {
                LogTextBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
                LogTextBox.ScrollToEnd(); 
        });
        }

        private void StartStopButton_Click(object sender, RoutedEventArgs e)
        {
            if (_tcpListener == null)
            {
                if (int.TryParse(PortTextBox.Text, out int port))
                {
                    StartServer(port);
                    StartStopButton.Content = "Stop Server";
                    PortTextBox.IsEnabled = false;
                }
                else
                {
                    MessageBox.Show("Invalid port number.");
                }
            }
            else
            {
                StopServer();
                StartStopButton.Content = "Start Server";
                PortTextBox.IsEnabled = true;
            }
        }

        private void StartServer(int port)
        {
            _cts = new CancellationTokenSource();
            _tcpListener = new TcpListener(IPAddress.Any, port);
            _tcpListener.Start();
            StatusText.Text = $"Status: Listening on 0.0.0.0:{port}";
            AppendLog($"TCP Server started on port {port}.");

            Task.Run(() => ListenForClientsAsync(_cts.Token));
        }

        private void StopServer()
        {
            _cts?.Cancel();
            _tcpListener?.Stop();
            _tcpListener = null;
            StatusText.Text = "Status: Stopped";
            AppendLog("TCP Server stopped.");
        }

        private async Task ListenForClientsAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var client = await _tcpListener!.AcceptTcpClientAsync(token);
                    AppendLog($"Client connected: {client.Client.RemoteEndPoint}");
                    _ = HandleClientAsync(client, token);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    AppendLog($"Listener error: {ex.Message}");
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken token)
        {
            using (client)
            using (var stream = client.GetStream())
            using (var ms = new MemoryStream())
            {
                _activeStream = stream;
                bool clearedForThisJob = false;

                byte[] buffer = new byte[4096];
                int bytesRead;

                while ((bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length, token)) > 0)
                {
                    ms.Write(buffer, 0, bytesRead);
                    if (!stream.DataAvailable)
                    {
                        byte[] received = ms.ToArray();
                        ms.SetLength(0);

                        Dispatcher.Invoke(() =>
                        {
                            if (!clearedForThisJob && (ClearOnNewPrintCheck?.IsChecked ?? true))
                            {
                                _parser.ClearDocument();
                                clearedForThisJob = true;
                            }

                            _parser.Parse(received);
                            StatusText.Text = $"Received {received.Length} bytes at {DateTime.Now:HH:mm:ss}";
                            AppendLog($"RX ({received.Length}B): {BitConverter.ToString(received, 0, Math.Min(32, received.Length))}...");
                        });
                    }
                }
                _activeStream = null;
                AppendLog("Client disconnected.");
            }
        }

        private void Sensor_Changed(object sender, RoutedEventArgs e)
        {
            if (OnlineCheck == null) return;
            _hwState.IsOnline = OnlineCheck.IsChecked == true;
            if (CoverOpenCheck != null)
            {
                _hwState.CoverOpen = CoverOpenCheck.IsChecked == true;
                _hwState.PaperOut = PaperOutCheck.IsChecked == true;
            }

            if(PaperNearEndCheck != null)
            _hwState.PaperNearEnd = PaperNearEndCheck.IsChecked == true;
        }

        private void PaperWidthCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (PaperContainer == null) return;
            PaperContainer.Width = PaperWidthCombo.SelectedIndex == 0 ? 256 : 384;
        }

        private void ClearButton_Click(object sender, RoutedEventArgs e)
        {
            ReceiptDocument.Blocks.Clear();
            LogTextBox.Clear();
            InitializeParser();
        }



        private void SavePngButton_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new SaveFileDialog
            {
                Filter = "PNG Image|*.png",
                FileName = $"Receipt_{DateTime.Now:yyyyMMdd_HHmmss}.png"
            };

            if (dlg.ShowDialog() != true)
                return;

            try
            {
                // PaperContainer already sizes to the full flow content (the inner viewer has scrolling disabled),
                // so render it directly; cloning via XamlWriter/XamlReader fails on WriteableBitmap images.
                PaperContainer.UpdateLayout();
                double width = PaperContainer.ActualWidth;
                double fullHeight = PaperContainer.ActualHeight;

                if (width < 1 || double.IsNaN(fullHeight) || double.IsInfinity(fullHeight) || fullHeight < 1)
                    throw new InvalidOperationException("Receipt has no rendered content to export.");

                var dpi = VisualTreeHelper.GetDpi(PaperContainer);
                int pixelWidth = Math.Max(1, (int)Math.Ceiling(width * dpi.DpiScaleX));
                int pixelHeight = Math.Max(1, (int)Math.Ceiling(fullHeight * dpi.DpiScaleY));

                // Guard against WIC/GPU max texture height (typically 16384 or 32768 px)
                const int maxPixelDimension = 16384;
                double renderScale = 1.0;
                if (pixelHeight > maxPixelDimension)
                {
                    renderScale = (double)maxPixelDimension / pixelHeight;
                    pixelHeight = maxPixelDimension;
                    pixelWidth = Math.Max(1, (int)Math.Round(pixelWidth * renderScale));
                }

                var rtb = new RenderTargetBitmap(
                    pixelWidth,
                    pixelHeight,
                    96.0 * dpi.DpiScaleX * renderScale,
                    96.0 * dpi.DpiScaleY * renderScale,
                    PixelFormats.Pbgra32);

                var visual = new DrawingVisual();
                using (var dc = visual.RenderOpen())
                {
                    dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, fullHeight));
                    var vb = new VisualBrush(PaperContainer) { Stretch = Stretch.None };
                    dc.DrawRectangle(vb, null, new Rect(0, 0, width, fullHeight));
                }

                rtb.Render(visual);

                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(rtb));

                using var fs = new FileStream(dlg.FileName, FileMode.Create, FileAccess.Write, FileShare.None);
                encoder.Save(fs);

                AppendLog($"Saved receipt PNG ({pixelWidth}x{pixelHeight}, height={fullHeight:F0} DIP) to {dlg.FileName}");
            }
            catch (Exception ex)
            {
                AppendLog($"Failed to save receipt PNG: {ex.Message}");
                MessageBox.Show(
                    $"Could not save PNG:\n{ex.Message}",
                    "Export Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }


        private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T match)
                    return match;

                var nested = FindVisualChild<T>(child);
                if (nested != null)
                    return nested;
            }
            return null;
        }

        private byte[] BuildSampleLogoRaster()
        {
            // 64x32 px (8 bytes wide x 32 lines high) checkerboard/border logo
            int widthBytes = 8;
            int height = 32;
            byte[] data = new byte[widthBytes * height];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < widthBytes; x++)
                {
                    if (y < 3 || y >= height - 3 || x == 0 || x == widthBytes - 1)
                        data[y * widthBytes + x] = 0xFF;
                    else if ((y / 4 + x) % 2 == 0)
                        data[y * widthBytes + x] = 0xAA;
                    else
                        data[y * widthBytes + x] = 0x55;
                }
            }
            return data;
        }

        private void TestPrintButton_Click(object sender, RoutedEventArgs e)
        {
            using var ms = new MemoryStream();
            void W(params byte[] b) => ms.Write(b, 0, b.Length);
            void T(string s) => ms.Write(Encoding.ASCII.GetBytes(s), 0, s.Length);

            W(0x1B, 0x40);                 // Init
            W(0x1B, 0x61, 0x01);           // Center

            // Sample Raster Bit Image (GS v 0)
            byte[] logo = BuildSampleLogoRaster();
            W(0x1D, 0x76, 0x30, 0x00, 8, 0, 32, 0);
            W(logo);

            W(0x1D, 0x21, 0x11);           // 2x Size
            W(0x1B, 0x45, 0x01);           // Bold ON
            T("ACME ROASTERS\n");
            W(0x1D, 0x21, 0x00);           // Normal Size
            W(0x1B, 0x45, 0x00);           // Bold OFF
            T("42 Thermal Way, Suite 100\n");

            // Double Width Only Test
            W(0x1D, 0x21, 0x10);
            T("DOUBLE WIDTH\n");
            W(0x1D, 0x21, 0x00);

            // Inverted Banner
            W(0x1D, 0x42, 0x01);
            T("  ORDER #1042  \n");
            W(0x1D, 0x42, 0x00);
            T("--------------------------------\n");

            W(0x1B, 0x61, 0x00);           // Left
            T("1x Flat White              $4.50\n");
            T("2x Almond Croissant        $8.00\n");
            T("--------------------------------\n");

            W(0x1B, 0x61, 0x02);           // Right
            W(0x1B, 0x45, 0x01);           // Bold
            T("TOTAL: $12.50\n");
            W(0x1B, 0x45, 0x00);

            // Barcode (CODE39 - NUL terminated)
            W(0x1B, 0x61, 0x01);
            W(0x1D, 0x6B, 0x04);
            T("10429981");
            W(0x00);

            // Real Scannable QR Code (GS ( k)
            string qrData = "https://example.com/receipt/1042";
            byte[] qrBytes = Encoding.UTF8.GetBytes(qrData);
            int pLen = qrBytes.Length + 3;
            W(0x1D, 0x28, 0x6B, 0x03, 0x00, 0x31, 0x43, 0x05); // Module size 5
            W(0x1D, 0x28, 0x6B, 0x03, 0x00, 0x31, 0x45, 0x31); // ECC Level M
            W(0x1D, 0x28, 0x6B, (byte)(pLen % 256), (byte)(pLen / 256), 0x31, 0x50, 0x30);
            W(qrBytes);
            W(0x1D, 0x28, 0x6B, 0x03, 0x00, 0x31, 0x51, 0x30); // Print

            // Cash Drawer Kick + Cut
            W(0x1B, 0x70, 0x00, 0x19, 0xFA);
            W(0x1B, 0x64, 0x02);
            W(0x1D, 0x56, 0x00);

            _parser.Parse(ms.ToArray());
        }

        protected override void OnClosed(EventArgs e)
        {
            StopServer();
            base.OnClosed(e);
        }
    }
}
