# ESC/POS Emulator – Usage Guide

How to run the emulator and how to send receipts to it from C#.

## 1. Requirements

- Windows
- .NET 8 SDK (the app targets `net8.0-windows` / WPF)

## 2. Run the emulator

```bash
dotnet run --project EscPosEmulator
```

Or open `EscPosEmulator.sln` in Visual Studio and press **F5**.

### UI overview

| Control | Purpose |
|---|---|
| **Port** (default `9100`) | TCP port the emulator listens on |
| **Start Server / Stop Server** | Starts or stops the TCP listener (`0.0.0.0:<port>`) |
| **Send Test Receipt (Image + QR)** | Renders a built-in sample receipt, no network needed |
| **Save PNG** | Exports the rendered receipt as a PNG image |
| **Clear Paper** | Clears the rendered receipt |
| **Auto-Clear** | Clears the paper at the start of every new connection / print job |
| **58mm / 80mm** | Switches paper width (32 or 42 characters per line) |
| **Simulated Printer Sensors** | Online, Cover Open, Paper Out, Paper Near End. These are reported back to the client for `DLE EOT` status requests |

### Quick check

1. Click **Start Server**.
2. Send data from your application (see below) to `127.0.0.1:9100`.
3. The receipt appears on the virtual paper and every received packet is shown in the log.

## 3. Calling the emulator from C#

The emulator behaves like a network receipt printer using raw TCP ("RAW / JetDirect", port 9100). Open a `TcpClient`, write ESC/POS bytes, and close the connection.

### 3.1 Minimal example

```csharp
using System.Net.Sockets;
using System.Text;

using var client = new TcpClient();
await client.ConnectAsync("127.0.0.1", 9100);
using var stream = client.GetStream();

var data = new List<byte>();
data.AddRange(new byte[] { 0x1B, 0x40 });          // ESC @  initialize
data.AddRange(new byte[] { 0x1B, 0x61, 0x01 });    // ESC a 1 center
data.AddRange(Encoding.ASCII.GetBytes("HELLO WORLD\n"));
data.AddRange(new byte[] { 0x1B, 0x64, 0x03 });    // ESC d 3 feed 3 lines
data.AddRange(new byte[] { 0x1D, 0x56, 0x00 });    // GS V 0  cut

await stream.WriteAsync(data.ToArray());
await stream.FlushAsync();
```

### 3.2 Reusable receipt builder

```csharp
using System.Net.Sockets;
using System.Text;

public sealed class EscPosBuilder
{
	private readonly List<byte> _buf = new();

	static EscPosBuilder() =>
		Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

	public EscPosBuilder Initialize()                 => Raw(0x1B, 0x40);
	public EscPosBuilder Bold(bool on)                => Raw(0x1B, 0x45, (byte)(on ? 1 : 0));
	public EscPosBuilder Underline(bool on)           => Raw(0x1B, 0x2D, (byte)(on ? 1 : 0));
	public EscPosBuilder Inverted(bool on)            => Raw(0x1D, 0x42, (byte)(on ? 1 : 0));
	public EscPosBuilder Left()                       => Raw(0x1B, 0x61, 0);
	public EscPosBuilder Center()                     => Raw(0x1B, 0x61, 1);
	public EscPosBuilder Right()                      => Raw(0x1B, 0x61, 2);
	public EscPosBuilder Feed(byte lines)             => Raw(0x1B, 0x64, lines);
	public EscPosBuilder Cut()                        => Raw(0x1D, 0x56, 0x00);
	public EscPosBuilder OpenDrawer()                 => Raw(0x1B, 0x70, 0x00, 0x19, 0xFA);

	// Width / height multiplier, 1..8 each (GS ! n)
	public EscPosBuilder Size(int width = 1, int height = 1) =>
		Raw(0x1D, 0x21, (byte)(((width - 1) << 4) | (height - 1)));

	public EscPosBuilder Text(string s)               => Raw(Encoding.GetEncoding(437).GetBytes(s));
	public EscPosBuilder Line(string s = "")          => Text(s + "\n");

	// CODE39 barcode (GS k 4 ... NUL)
	public EscPosBuilder Code39(string value) =>
		Raw(0x1D, 0x6B, 0x04).Raw(Encoding.ASCII.GetBytes(value)).Raw(0x00);

	// QR code (GS ( k), module size 1..16, ecc: 0x30=L 0x31=M 0x32=Q 0x33=H
	public EscPosBuilder QrCode(string value, byte moduleSize = 5, byte ecc = 0x31)
	{
		var payload = Encoding.UTF8.GetBytes(value);
		int pLen = payload.Length + 3;
		Raw(0x1D, 0x28, 0x6B, 0x03, 0x00, 0x31, 0x43, moduleSize);              // module size
		Raw(0x1D, 0x28, 0x6B, 0x03, 0x00, 0x31, 0x45, ecc);                     // error correction
		Raw(0x1D, 0x28, 0x6B, (byte)(pLen % 256), (byte)(pLen / 256), 0x31, 0x50, 0x30); // store
		Raw(payload);
		return Raw(0x1D, 0x28, 0x6B, 0x03, 0x00, 0x31, 0x51, 0x30);             // print
	}

	public EscPosBuilder Raw(params byte[] bytes) { _buf.AddRange(bytes); return this; }

	public byte[] ToArray() => _buf.ToArray();

	public static async Task SendAsync(byte[] data, string host = "127.0.0.1", int port = 9100)
	{
		using var client = new TcpClient();
		await client.ConnectAsync(host, port);
		using var stream = client.GetStream();
		await stream.WriteAsync(data);
		await stream.FlushAsync();
	}
}
```

Usage:

```csharp
var receipt = new EscPosBuilder()
	.Initialize()
	.Center().Size(2, 2).Bold(true).Line("ACME ROASTERS")
	.Size().Bold(false).Line("42 Thermal Way")
	.Line("--------------------------------")
	.Left()
	.Line("1x Flat White              $4.50")
	.Line("2x Almond Croissant        $8.00")
	.Line("--------------------------------")
	.Right().Bold(true).Line("TOTAL: $12.50")
	.Center().Bold(false).QrCode("https://example.com/receipt/1042")
	.OpenDrawer()
	.Feed(3)
	.Cut()
	.ToArray();

await EscPosBuilder.SendAsync(receipt);
```

### 3.3 Reading printer status (`DLE EOT n`)

The emulator answers real-time status requests with one byte. Toggle the **Simulated Printer Sensors** checkboxes to change the reply.

```csharp
using System.Net.Sockets;

using var client = new TcpClient();
await client.ConnectAsync("127.0.0.1", 9100);
using var stream = client.GetStream();

// DLE EOT 2 = offline cause status (cover open / paper out)
await stream.WriteAsync(new byte[] { 0x10, 0x04, 0x02 });

var reply = new byte[1];
using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
int read = await stream.ReadAsync(reply, cts.Token);

if (read == 1)
{
	bool coverOpen = (reply[0] & 0x04) != 0;
	bool paperOut  = (reply[0] & 0x20) != 0;
	Console.WriteLine($"Status 0x{reply[0]:X2}  cover open: {coverOpen}  paper out: {paperOut}");
}
```

| Request | Meaning | Bits set by the emulator |
|---|---|---|
| `10 04 01` | Printer status | `0x08` offline, `0x04` drawer open |
| `10 04 02` | Offline cause | `0x04` cover open, `0x20` paper out |
| `10 04 04` | Paper sensor | `0x0C` near end, `0x60` paper out |

The base reply value is `0x12`.

### 3.4 Using an existing printer library

Any library that can print to a network printer works. Point it at `127.0.0.1`, port `9100`. For example, with ESCPOS_NET:

```csharp
var printer = new ESCPOS_NET.NetworkPrinter(new ESCPOS_NET.NetworkPrinterSettings
{
	ConnectionString = "127.0.0.1:9100"
});
```

## 4. Behavior notes

- Data is processed whenever a read from the socket drains the available bytes. Send one whole receipt in one `WriteAsync` call where possible.
- With **Auto-Clear** enabled, the paper is cleared when a new connection is opened. Keep one connection open to build a receipt over several writes.
- The emulator listens on all interfaces (`0.0.0.0`). Allow it through the Windows Firewall if you connect from another machine, and use that machine's IP instead of `127.0.0.1`.
- Text is encoded with code page 437 by default. Use `ESC t n` to switch (`0` = CP437, `2` = CP850, `16` = CP1252).

## 5. Supported commands

| Command | Bytes | Description |
|---|---|---|
| LF / CR / HT | `0A` / `0D` / `09` | Line feed, ignored, tab (4 spaces) |
| Initialize | `1B 40` | Reset formatting |
| Bold | `1B 45 n` | Emphasis on/off |
| Underline | `1B 2D n` | Underline on/off |
| Line spacing | `1B 33 n`, `1B 32` | Set / default |
| Justification | `1B 61 n` | 0 left, 1 center, 2 right |
| Feed lines | `1B 64 n` | Feed n lines |
| Cash drawer | `1B 70 m t1 t2` | Kick drawer |
| Code page | `1B 74 n` | 0, 2, 16 |
| Bit image (legacy) | `1B 2A m nL nH d...` | 8-dot / 24-dot |
| Character size | `1D 21 n` | Width / height multiplier |
| Inverted text | `1D 42 n` | White on black |
| Cut | `1D 56 m` | Paper cut marker |
| Raster image | `1D 76 30 m xL xH yL yH d...` | Bit image |
| Barcode | `1D 6B m ...` | 1D barcodes |
| QR code | `1D 28 6B ...` | Model/size/ECC/store/print |
| Real-time status | `10 04 n` | Replies with a status byte |

## 6. Troubleshooting

| Problem | Fix |
|---|---|
| `Connection refused` | Click **Start Server** and check the port number |
| Port already in use | Choose another port and use it in your client |
| Nothing renders | Check the log for `RX (...)` lines, and send `ESC @` first |
| Status request times out | Use the same connection for the request and the read |
