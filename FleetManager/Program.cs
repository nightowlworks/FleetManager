using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Data.Sqlite;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new FleetManagerForm());
    }
}

internal sealed record FirmwareEntry(
    string VersionKey,
    string FileName,
    string FullPath,
    long SizeBytes,
    DateTime LastWriteUtc
);

internal sealed record DeviceRecord(
    string DeviceId,
    string CurrentVersion,
    string TargetVersion,
    string TargetSetUtc,
    string LastContactUtc,
    string OtaDoneUtc
);

internal sealed record HttpRequestInfo(
    string Method,
    string Path,
    Dictionary<string, string> Query
);

internal sealed record ApiCheckResult(
    string TargetVersion,
    string ResponseBody
);

internal sealed class BindAddressItem
{
    public IPAddress Address { get; }
    public string InterfaceName { get; }

    public BindAddressItem(IPAddress address, string interfaceName)
    {
        Address = address;
        InterfaceName = interfaceName;
    }

    public override string ToString()
    {
        return $"{Address}  ({InterfaceName})";
    }
}

internal sealed class FirmwareAssignmentDialog : Form
{
    private readonly Label _deviceLabel = new();
    private readonly Label _selectedLabel = new();
    private readonly ListBox _firmwareList = new();
    private readonly Button _assignButton = new();
    private readonly Button _cancelButton = new();

    public string? SelectedVersion { get; private set; }

    public FirmwareAssignmentDialog(string deviceId, IReadOnlyList<FirmwareEntry> firmwareEntries, string currentVersion, string currentTarget)
    {
        Text = "Firmware zuweisen";
        Width = 620;
        Height = 520;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 5,
            Padding = new Padding(14),
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _deviceLabel.AutoSize = true;
        _deviceLabel.Font = new Font("Segoe UI Semibold", 11f);
        _deviceLabel.Text =
            $"Device ID: {deviceId}    Aktuell: {(string.IsNullOrWhiteSpace(currentVersion) ? "-" : currentVersion)}    Zugewiesen: {(string.IsNullOrWhiteSpace(currentTarget) ? "-" : currentTarget)}";
        root.Controls.Add(_deviceLabel, 0, 0);

        var hintLabel = new Label
        {
            AutoSize = true,
            Text = "Firmware aus der Liste auswählen. Die Zuweisung erfolgt erst nach ausdrücklicher Bestätigung.",
            Margin = new Padding(0, 8, 0, 8)
        };
        root.Controls.Add(hintLabel, 0, 1);

        _firmwareList.Dock = DockStyle.Fill;
        _firmwareList.Font = new Font("Consolas", 10.5f);
        _firmwareList.IntegralHeight = false;
        _firmwareList.HorizontalScrollbar = true;
        foreach (FirmwareEntry entry in firmwareEntries)
        {
            _firmwareList.Items.Add($"{entry.VersionKey}    [{entry.FileName}]    {entry.LastWriteUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        }
        _firmwareList.SelectedIndexChanged += (_, _) => UpdateSelectedLabel(firmwareEntries);
        _firmwareList.DoubleClick += (_, _) => TryAccept(deviceId, firmwareEntries);
        if (_firmwareList.Items.Count > 0)
            _firmwareList.SelectedIndex = 0;
        root.Controls.Add(_firmwareList, 0, 2);

        _selectedLabel.AutoSize = true;
        _selectedLabel.Font = new Font("Segoe UI", 10f);
        _selectedLabel.Margin = new Padding(0, 10, 0, 6);
        root.Controls.Add(_selectedLabel, 0, 3);

        var buttonPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            WrapContents = false
        };

        _assignButton.Text = "Zuweisen";
        _assignButton.Width = 110;
        _assignButton.Height = 34;
        _assignButton.Click += (_, _) => TryAccept(deviceId, firmwareEntries);

        _cancelButton.Text = "Abbrechen";
        _cancelButton.Width = 110;
        _cancelButton.Height = 34;
        _cancelButton.Click += (_, _) => DialogResult = DialogResult.Cancel;

        buttonPanel.Controls.Add(_assignButton);
        buttonPanel.Controls.Add(_cancelButton);
        root.Controls.Add(buttonPanel, 0, 4);

        Controls.Add(root);

        AcceptButton = _assignButton;
        CancelButton = _cancelButton;

        UpdateSelectedLabel(firmwareEntries);
    }

    private void UpdateSelectedLabel(IReadOnlyList<FirmwareEntry> firmwareEntries)
    {
        if (_firmwareList.SelectedIndex < 0 || _firmwareList.SelectedIndex >= firmwareEntries.Count)
        {
            _selectedLabel.Text = "Ausgewählte Firmware: -";
            return;
        }

        _selectedLabel.Text = $"Ausgewählte Firmware: {firmwareEntries[_firmwareList.SelectedIndex].VersionKey}";
    }

    private void TryAccept(string deviceId, IReadOnlyList<FirmwareEntry> firmwareEntries)
    {
        if (_firmwareList.SelectedIndex < 0 || _firmwareList.SelectedIndex >= firmwareEntries.Count)
        {
            MessageBox.Show(this, "Bitte zuerst eine Firmware auswählen.", "Auswahl fehlt", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        string version = firmwareEntries[_firmwareList.SelectedIndex].VersionKey;

        DialogResult confirm = MessageBox.Show(
            this,
            $"Folgende Zuweisung wird gesetzt:\n\nDevice ID: {deviceId}\nFirmware: {version}\n\nWirklich zuweisen?",
            "Firmware-Zuweisung bestätigen",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning);

        if (confirm != DialogResult.Yes)
            return;

        SelectedVersion = version;
        DialogResult = DialogResult.OK;
    }
}

public sealed class FleetManagerForm : Form
{
    private const string AppVersion = "1.2.0";
    private const int DefaultHttpPort = 4000;
    private const int MaxHeaderBytes = 16 * 1024;

    private readonly object _stateLock = new();

    private readonly string _appDir = AppContext.BaseDirectory;
    private readonly string _dbPath;
    private readonly string _defaultFirmwareDir;
    private readonly string _assetsDir;

    private readonly Button _serverToggleButton = new();
    private readonly Button _helpButton = new();

    private readonly NumericUpDown _httpPortUpDown = new();
    private readonly ComboBox _bindIpComboBox = new();
    private readonly Button _refreshIpButton = new();

    private readonly TextBox _firmwareDirTextBox = new();
    private readonly Button _browseFirmwareButton = new();
    private readonly Button _rescanFirmwareButton = new();
    private readonly Button _clearLogButton = new();
    private readonly Label _infoLabel = new();

    private readonly SplitContainer _split = new();
    private readonly DataGridView _grid = new();
    private readonly TextBox _logBox = new();

    private readonly PictureBox _headerLogoBox = new();
    private readonly Label _headerTitleLabel = new();
    private readonly Label _headerSubtitleLabel = new();

    private readonly System.Windows.Forms.Timer _uiTimer = new();
    private readonly System.Windows.Forms.Timer _firmwareScanTimer = new();

    private CancellationTokenSource? _cts;
    private TcpListener? _listener;
    private Task? _acceptLoopTask;
    private volatile bool _serverRunning;

    private readonly Queue<string> _pendingLog = new();
    private readonly object _logLock = new();

    private Dictionary<string, FirmwareEntry> _firmwareByVersion =
        new(StringComparer.OrdinalIgnoreCase);

    private Dictionary<string, FirmwareEntry> _firmwareByFileName =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly HashSet<string> _activeHttpConnections =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly object _httpConnLock = new();

    private volatile bool _gridReloadNeeded = true;

    private Image? _headerLogoImage;
    private Icon? _appIcon;
    private IntPtr _iconHandle = IntPtr.Zero;

    private static readonly Color HeaderBackColor = Color.FromArgb(43, 43, 43);
    private static readonly Color OrangePendingColor = Color.FromArgb(255, 243, 224);
    private static readonly Color OrangePendingSelectionColor = Color.FromArgb(255, 183, 77);
    private static readonly Color GreenDoneColor = Color.FromArgb(232, 245, 233);
    private static readonly Color GreenDoneSelectionColor = Color.FromArgb(102, 187, 106);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool DestroyIcon(IntPtr handle);

    private sealed record DeviceDbState(string TargetVersion, string OtaDoneUtc);

    public FleetManagerForm()
    {
        _dbPath = Path.Combine(_appDir, "fleet.sqlite");
        _defaultFirmwareDir = Path.Combine(_appDir, "firmware");
        _assetsDir = Path.Combine(_appDir, "Assets");

        Directory.CreateDirectory(_defaultFirmwareDir);

        Text = $"FleetManager {AppVersion}";
        Width = 1600;
        Height = 920;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(1180, 760);

        ApplyBranding();
        BuildUi();
        RefreshBindIpList(selectPreferred: true);

        EnsureDatabase();
        RescanFirmware(logIfChanged: true);

        _uiTimer.Interval = 300;
        _uiTimer.Tick += (_, _) =>
        {
            if (_gridReloadNeeded)
            {
                ReloadGridFromDatabase();
                _gridReloadNeeded = false;
            }

            RefreshInfoLabel();
            FlushLog();
        };

        _firmwareScanTimer.Interval = 3000;
        _firmwareScanTimer.Tick += (_, _) => RescanFirmware(logIfChanged: false);

        Shown += async (_, _) =>
        {
            ReloadGridFromDatabase();
            await StartServerAsync();
        };

        FormClosing += (_, _) => StopServer();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        try
        {
            _headerLogoImage?.Dispose();
        }
        catch
        {
        }

        try
        {
            _appIcon?.Dispose();
        }
        catch
        {
        }

        try
        {
            if (_iconHandle != IntPtr.Zero)
            {
                DestroyIcon(_iconHandle);
                _iconHandle = IntPtr.Zero;
            }
        }
        catch
        {
        }

        base.OnFormClosed(e);
    }

    // =========================================================================================
    // BRANDING / UI
    // =========================================================================================

    private void ApplyBranding()
    {
        string? icoPath = FindAssetPath("appicon.ico");
        string? pngPath = FindAssetPath("logo.png");

        if (!string.IsNullOrWhiteSpace(icoPath) && File.Exists(icoPath))
        {
            _appIcon = new Icon(icoPath);
            Icon = _appIcon;
        }
        else if (!string.IsNullOrWhiteSpace(pngPath) && File.Exists(pngPath))
        {
            using Bitmap bmp = LoadBitmapNoLock(pngPath);
            _iconHandle = bmp.GetHicon();
            _appIcon = Icon.FromHandle(_iconHandle);
            Icon = _appIcon;
        }

        if (!string.IsNullOrWhiteSpace(pngPath) && File.Exists(pngPath))
        {
            _headerLogoImage = LoadImageNoLock(pngPath);
        }
    }

    private static Bitmap LoadBitmapNoLock(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        using var ms = new MemoryStream(bytes);
        using var img = Image.FromStream(ms);
        return new Bitmap(img);
    }

    private static Image LoadImageNoLock(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        using var ms = new MemoryStream(bytes);
        using var img = Image.FromStream(ms);
        return new Bitmap(img);
    }

    private string? FindAssetPath(string fileName)
    {
        string exactPath = Path.Combine(_assetsDir, fileName);
        if (File.Exists(exactPath))
            return exactPath;

        if (!Directory.Exists(_assetsDir))
            return null;

        string? match = Directory.GetFiles(_assetsDir)
            .FirstOrDefault(x => string.Equals(Path.GetFileName(x), fileName, StringComparison.OrdinalIgnoreCase));

        return match;
    }

    private void BuildUi()
    {
        var headerPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 111,
            BackColor = HeaderBackColor,
            Padding = new Padding(18, 10, 18, 10)
        };

        var headerTextPanel = new Panel
        {
            Dock = DockStyle.Fill
        };

        _headerTitleLabel.Dock = DockStyle.Top;
        _headerTitleLabel.Height = 50;
        _headerTitleLabel.Text = "OTA FleetManager";
        _headerTitleLabel.ForeColor = Color.White;
        _headerTitleLabel.Font = new Font("Segoe UI Bold", 22f, FontStyle.Bold);

        _headerSubtitleLabel.Dock = DockStyle.Top;
        _headerSubtitleLabel.Height = 44;
        _headerSubtitleLabel.Text = $"OTA HTTP Server  ·  Version {AppVersion}";
        _headerSubtitleLabel.ForeColor = Color.FromArgb(222,39,30);
        _headerSubtitleLabel.Font = new Font("Segoe UI", 10.5f);

        headerTextPanel.Controls.Add(_headerSubtitleLabel);
        headerTextPanel.Controls.Add(_headerTitleLabel);

        _headerLogoBox.Dock = DockStyle.Right;
        _headerLogoBox.Width = 220;
        _headerLogoBox.SizeMode = PictureBoxSizeMode.Zoom;
        _headerLogoBox.BackColor = Color.Transparent;
        _headerLogoBox.Image = _headerLogoImage;

        headerPanel.Controls.Add(_headerLogoBox);
        headerPanel.Controls.Add(headerTextPanel);

        var topContainer = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 1,
            RowCount = 4,
            Padding = new Padding(10, 10, 10, 6)
        };
        topContainer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        var row1 = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
            FlowDirection = FlowDirection.LeftToRight,
            Margin = new Padding(0, 0, 0, 6)
        };

        var row2 = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
            FlowDirection = FlowDirection.LeftToRight,
            Margin = new Padding(0, 0, 0, 6)
        };

        var row3 = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
            FlowDirection = FlowDirection.LeftToRight,
            Margin = new Padding(0, 0, 0, 6)
        };

        _serverToggleButton.Width = 150;
        _serverToggleButton.Height = 40;
        _serverToggleButton.Margin = new Padding(0, 0, 12, 0);
        _serverToggleButton.FlatStyle = FlatStyle.Flat;
        _serverToggleButton.UseVisualStyleBackColor = false;
        _serverToggleButton.Font = new Font("Segoe UI Semibold", 10.5f);
        _serverToggleButton.Click += async (_, _) => await ToggleServerAsync();
        row1.Controls.Add(_serverToggleButton);

        _helpButton.Text = "Hilfe";
        _helpButton.Width = 90;
        _helpButton.Height = 40;
        _helpButton.Margin = new Padding(0, 0, 14, 0);
        _helpButton.Click += (_, _) => ShowHelpDialog();
        row1.Controls.Add(_helpButton);

        row1.Controls.Add(new Label
        {
            AutoSize = true,
            Text = "HTTP Port:",
            Margin = new Padding(0, 11, 6, 0)
        });

        _httpPortUpDown.Minimum = 1;
        _httpPortUpDown.Maximum = 65535;
        _httpPortUpDown.Value = DefaultHttpPort;
        _httpPortUpDown.Width = 90;
        row1.Controls.Add(_httpPortUpDown);

        row1.Controls.Add(new Label
        {
            AutoSize = true,
            Text = "Bind-IP:",
            Margin = new Padding(14, 11, 6, 0)
        });

        _bindIpComboBox.Width = 300;
        _bindIpComboBox.DropDownStyle = ComboBoxStyle.DropDownList;
        row1.Controls.Add(_bindIpComboBox);

        _refreshIpButton.Text = "Aktualisieren";
        _refreshIpButton.Width = 110;
        _refreshIpButton.Height = 30;
        _refreshIpButton.Click += (_, _) => RefreshBindIpList(selectPreferred: false);
        row1.Controls.Add(_refreshIpButton);

        row2.Controls.Add(new Label
        {
            AutoSize = true,
            Text = "Firmware-Ordner:",
            Margin = new Padding(0, 8, 6, 0)
        });

        _firmwareDirTextBox.Width = 500;
        _firmwareDirTextBox.Text = _defaultFirmwareDir;
        row2.Controls.Add(_firmwareDirTextBox);

        _browseFirmwareButton.Text = "Durchsuchen";
        _browseFirmwareButton.Width = 110;
        _browseFirmwareButton.Height = 30;
        _browseFirmwareButton.Click += (_, _) => BrowseFirmwareDirectory();
        row2.Controls.Add(_browseFirmwareButton);

        _rescanFirmwareButton.Text = "Neu scannen";
        _rescanFirmwareButton.Width = 110;
        _rescanFirmwareButton.Height = 30;
        _rescanFirmwareButton.Click += (_, _) =>
        {
            RescanFirmware(logIfChanged: true);
            _gridReloadNeeded = true;
        };
        row2.Controls.Add(_rescanFirmwareButton);

        _clearLogButton.Text = "Log löschen";
        _clearLogButton.Width = 110;
        _clearLogButton.Height = 30;
        _clearLogButton.Click += (_, _) => _logBox.Clear();
        row3.Controls.Add(_clearLogButton);

        _infoLabel.Dock = DockStyle.Fill;
        _infoLabel.Height = 30;
        _infoLabel.Padding = new Padding(0, 4, 0, 0);
        _infoLabel.TextAlign = ContentAlignment.MiddleLeft;
        _infoLabel.Font = new Font("Segoe UI", 9.5f);

        topContainer.Controls.Add(row1, 0, 0);
        topContainer.Controls.Add(row2, 0, 1);
        topContainer.Controls.Add(row3, 0, 2);
        topContainer.Controls.Add(_infoLabel, 0, 3);

        _split.Dock = DockStyle.Fill;
        _split.Orientation = Orientation.Horizontal;
        _split.SplitterDistance = 620;

        _grid.Dock = DockStyle.Fill;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.AllowUserToResizeRows = false;
        _grid.MultiSelect = false;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.RowHeadersVisible = false;
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
        _grid.EditMode = DataGridViewEditMode.EditProgrammatically;
        _grid.DataError += (_, _) => { };
        _grid.CellContentClick += Grid_CellContentClick;
        _grid.Font = new Font("Segoe UI", 10.5f);
        _grid.ColumnHeadersDefaultCellStyle.Font = new Font("Segoe UI Semibold", 10.5f);
        _grid.RowTemplate.Height = 34;
        _grid.DefaultCellStyle.Padding = new Padding(2, 1, 2, 1);
        _grid.EnableHeadersVisualStyles = false;
        _grid.ColumnHeadersHeight = 38;
        _grid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(245, 245, 245);

        AddGridColumns();

        _logBox.Dock = DockStyle.Fill;
        _logBox.Multiline = true;
        _logBox.ReadOnly = true;
        _logBox.ScrollBars = ScrollBars.Vertical;
        _logBox.Font = new Font("Consolas", 10);

        _split.Panel1.Controls.Add(_grid);
        _split.Panel2.Controls.Add(_logBox);

        Controls.Add(_split);
        Controls.Add(topContainer);
        Controls.Add(headerPanel);

        UpdateServerToggleButtonUi();
    }

    private void AddGridColumns()
    {
        _grid.Columns.Clear();

        _grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "DeviceId",
            HeaderText = "Device ID",
            ReadOnly = true,
            Width = 110
        });

        _grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "CurrentVersion",
            HeaderText = "Aktuell",
            ReadOnly = true,
            Width = 270
        });

        _grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "TargetVersion",
            HeaderText = "Ziel-Firmware",
            ReadOnly = true,
            Width = 270
        });

        _grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "TargetSetUtc",
            HeaderText = "Zuweisung",
            ReadOnly = true,
            Width = 185
        });

        _grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "LastContactUtc",
            HeaderText = "Letzter Kontakt",
            ReadOnly = true,
            Width = 185
        });

        _grid.Columns.Add(new DataGridViewButtonColumn
        {
            Name = "AssignButton",
            HeaderText = "",
            Text = "Firmware...",
            UseColumnTextForButtonValue = true,
            Width = 120,
            FlatStyle = FlatStyle.Standard
        });

        _grid.Columns.Add(new DataGridViewButtonColumn
        {
            Name = "DeleteButton",
            HeaderText = "",
            Text = "Löschen",
            UseColumnTextForButtonValue = true,
            Width = 95,
            FlatStyle = FlatStyle.Standard
        });
    }

    private void UpdateServerToggleButtonUi()
    {
        if (_serverRunning)
        {
            _serverToggleButton.Text = "Server STOP";
            _serverToggleButton.BackColor = Color.FromArgb(200, 80, 80);
            _serverToggleButton.ForeColor = Color.White;
        }
        else
        {
            _serverToggleButton.Text = "Server START";
            _serverToggleButton.BackColor = Color.FromArgb(70, 150, 70);
            _serverToggleButton.ForeColor = Color.White;
        }
    }

    private async Task ToggleServerAsync()
    {
        if (_serverRunning)
            StopServer();
        else
            await StartServerAsync();
    }

    private void ShowHelpDialog()
    {
        using var form = new Form
        {
            Text = "Hilfe - FleetManager",
            Width = 940,
            Height = 740,
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.SizableToolWindow,
            MinimizeBox = false,
            MaximizeBox = true
        };

        string helpText =
@"FLEETMANAGER - FUNKTIONSWEISE

Überblick
---------
Dieses Programm ist der HTTP-Server für deine WT32-Geräte.
Die Geräte rufen zyklisch /api/check?id=0123&ver=initial.ino auf.

Wichtige Änderung gegenüber älteren Varianten
---------------------------------------------
- Neue Geräte bekommen STANDARDMÄSSIG KEINE Firmware zugewiesen.
- Eine Zuweisung erfolgt nur bewusst manuell pro Gerätezeile.
- Damit werden versehentliche OTA-Zuweisungen vermieden.

Ablauf eines Geräts
-------------------
1. Ein WT32 meldet sich per /api/check.
2. Ist die Device ID neu, wird sie automatisch in die Tabelle aufgenommen.
3. Die gemeldete aktuelle Firmware wird in ""Aktuell"" gespeichert.
4. Ohne zugewiesene Ziel-Firmware antwortet der Server mit OK.
5. Erst nach manueller Zuweisung kann ein Gerät ein OTA erhalten.
6. Meldet das Gerät später die Ziel-Firmware zurück, wird die Zeile grün.

Farblogik in der Tabelle
------------------------
Weiß:
  Noch keine Ziel-Firmware zugewiesen.

Orange:
  Ziel-Firmware wurde bewusst zugewiesen, aber das Gerät hat diese Firmware
  noch nicht als aktuelle Version zurückgemeldet.

Grün:
  Das Gerät hat die zugewiesene Ziel-Firmware zurückgemeldet.
  Damit ist die OTA-Zuweisung praktisch abgeschlossen.

Spalten
-------
Device ID
  4-stellige numerische Geräte-ID.

Aktuell
  Firmware, die das Gerät zuletzt gemeldet hat.

Ziel-Firmware
  Firmware, die man dem Gerät bewusst zugewiesen hat.

Zuweisung
  Zeitpunkt der letzten manuellen Zuweisung.

Letzter Kontakt
  Zeitpunkt des letzten erfolgreichen /api/check.

Firmware...
  Öffnet einen Dialog mit allen im Firmware-Ordner gefundenen .bin-Dateien.
  Dort wird eine Firmware ausgewählt.
  Die Zuweisung erfolgt erst nach ausdrücklicher Bestätigung mit Device ID
  und Firmwarename.

Löschen
  Entfernt die Gerätezeile aus der lokalen Datenbank.

Bedienelemente oben
-------------------
Server START / STOP
  Startet oder stoppt den HTTP-Server.

HTTP Port
  Port des FleetManagers. Für dein Setup typischerweise 4000.

Bind-IP
  Lokale IPv4-Adresse des PCs, auf der der FleetManager gebunden wird.
  Das ist wichtig, wenn mehrere Netzwerkadapter vorhanden sind.

Firmware-Ordner
  Verzeichnis mit den OTA-Dateien *.bin.

Wichtige Robustheitsdetails
---------------------------
- Geräte werden automatisch registriert.
- Keine automatische Zielzuweisung.
- Firmware wird nur geliefert, wenn die Datei im Firmware-Ordner existiert.
- Die lokale Datenbank bleibt zwischen Neustarts erhalten.
- Der Server lauscht explizit auf der gewählten Bind-IP.
- Es wird ein robuster HTTP-Accept-Loop verwendet.

Typischer Ablauf
----------------
1. FleetManager starten
2. Bind-IP für das 10.2.x.x-Netz prüfen
3. Firmware-Dateien in den Firmware-Ordner legen
4. WT32-Geräte starten
5. Geräte erscheinen automatisch in der Tabelle
6. Pro Gerät bewusst ""Firmware..."" anklicken
7. Firmware auswählen und Zuweisung bestätigen
8. Gerät meldet sich erneut und zieht das OTA
9. Zeile wechselt von orange auf grün";

        var box = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = false,
            Font = new Font("Consolas", 10),
            Text = helpText
        };

        var closeButton = new Button
        {
            Text = "Schließen",
            Dock = DockStyle.Bottom,
            Height = 38
        };
        closeButton.Click += (_, _) => form.Close();

        form.Controls.Add(box);
        form.Controls.Add(closeButton);
        form.ShowDialog(this);
    }

    // =========================================================================================
    // SERVER BIND-IP
    // =========================================================================================

    private void RefreshBindIpList(bool selectPreferred)
    {
        string? currentSelectedIp = (_bindIpComboBox.SelectedItem as BindAddressItem)?.Address.ToString();

        List<BindAddressItem> items = GetBindableIPv4Addresses();

        _bindIpComboBox.BeginUpdate();
        try
        {
            _bindIpComboBox.Items.Clear();

            foreach (BindAddressItem item in items)
                _bindIpComboBox.Items.Add(item);

            if (_bindIpComboBox.Items.Count == 0)
            {
                _bindIpComboBox.SelectedIndex = -1;
                return;
            }

            int indexToSelect = -1;

            if (!selectPreferred && !string.IsNullOrWhiteSpace(currentSelectedIp))
            {
                for (int i = 0; i < _bindIpComboBox.Items.Count; i++)
                {
                    if (_bindIpComboBox.Items[i] is BindAddressItem bi &&
                        string.Equals(bi.Address.ToString(), currentSelectedIp, StringComparison.OrdinalIgnoreCase))
                    {
                        indexToSelect = i;
                        break;
                    }
                }
            }

            if (indexToSelect < 0)
                indexToSelect = GetPreferredBindIndex(items);

            if (indexToSelect < 0)
                indexToSelect = 0;

            _bindIpComboBox.SelectedIndex = indexToSelect;
        }
        finally
        {
            _bindIpComboBox.EndUpdate();
        }
    }

    private static int GetPreferredBindIndex(List<BindAddressItem> items)
    {
        for (int i = 0; i < items.Count; i++)
        {
            byte[] b = items[i].Address.GetAddressBytes();

            bool isExactPreferred = b[0] == 10 && b[1] == 2;
            if (isExactPreferred)
                return i;
        }

        for (int i = 0; i < items.Count; i++)
        {
            byte[] bytes = items[i].Address.GetAddressBytes();
            bool isPrivate =
                bytes[0] == 10 ||
                (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                (bytes[0] == 192 && bytes[1] == 168);

            if (isPrivate)
                return i;
        }

        return items.Count > 0 ? 0 : -1;
    }

    private BindAddressItem? GetSelectedBindAddress()
    {
        return _bindIpComboBox.SelectedItem as BindAddressItem;
    }

    // =========================================================================================
    // SERVER START / STOP
    // =========================================================================================

    private async Task StartServerAsync()
    {
        if (_serverRunning)
            return;

        BindAddressItem? bind = GetSelectedBindAddress();
        if (bind is null)
        {
            Log("HTTP-Server konnte nicht starten: keine Bind-IP ausgewählt.");
            MessageBox.Show(this, "Keine gültige Bind-IP ausgewählt.", "Bind-IP fehlt", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        int port = (int)_httpPortUpDown.Value;
        var cts = new CancellationTokenSource();
        var listener = new TcpListener(bind.Address, port);

        try
        {
            listener.Start(200);
        }
        catch (Exception ex)
        {
            cts.Dispose();
            Log($"HTTP-Server konnte nicht starten: {ex.Message}");
            MessageBox.Show(this, $"HTTP-Server konnte nicht starten:\n{ex.Message}", "Startfehler", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        _cts = cts;
        _listener = listener;
        _serverRunning = true;

        _httpPortUpDown.Enabled = false;
        _bindIpComboBox.Enabled = false;
        _refreshIpButton.Enabled = false;

        _uiTimer.Start();
        _firmwareScanTimer.Start();

        _acceptLoopTask = Task.Run(() => AcceptLoopAsync(listener, cts.Token));

        UpdateServerToggleButtonUi();

        Log($"FleetManager gestartet auf {bind.Address}:{port}");
        Log($"Datenbank: {Path.GetFileName(_dbPath)}");
        Log($"Firmware-Ordner: {GetFirmwareDirectory()}");

        await Task.CompletedTask;
    }

    private void StopServer()
    {
        var cts = _cts;
        var listener = _listener;

        _cts = null;
        _listener = null;
        _serverRunning = false;

        _uiTimer.Stop();
        _firmwareScanTimer.Stop();

        _httpPortUpDown.Enabled = true;
        _bindIpComboBox.Enabled = true;
        _refreshIpButton.Enabled = true;

        try
        {
            cts?.Cancel();
        }
        catch
        {
        }

        try
        {
            listener?.Stop();
        }
        catch
        {
        }

        try
        {
            _acceptLoopTask = null;
        }
        catch
        {
        }

        try
        {
            cts?.Dispose();
        }
        catch
        {
        }

        UpdateServerToggleButtonUi();
        Log("FleetManager gestoppt");
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client;

                try
                {
                    client = await listener.AcceptTcpClientAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException ex)
                {
                    if (cancellationToken.IsCancellationRequested)
                        break;

                    Log($"HTTP Accept-Fehler: {ex.Message}");
                    await Task.Delay(250, cancellationToken);
                    continue;
                }

                client.NoDelay = true;

                string remote = client.Client.RemoteEndPoint?.ToString() ?? "(unbekannt)";
                lock (_httpConnLock)
                {
                    _activeHttpConnections.Add(remote);
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await HandleClientAsync(client, remote, cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        Log($"HTTP-Clientfehler {remote}: {ex.Message}");
                    }
                    finally
                    {
                        lock (_httpConnLock)
                        {
                            _activeHttpConnections.Remove(remote);
                        }

                        try { client.Dispose(); } catch { }
                    }
                }, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            if (!cancellationToken.IsCancellationRequested)
                Log($"HTTP-Serverfehler: {ex.Message}");
        }
    }

    private async Task HandleClientAsync(TcpClient client, string remote, CancellationToken cancellationToken)
    {
        using NetworkStream stream = client.GetStream();

        HttpRequestInfo? request = await ReadHttpRequestAsync(stream, cancellationToken);
        if (request is null)
        {
            await WritePlainResponseAsync(stream, 400, "Bad Request", "BAD REQUEST");
            return;
        }

        if (!string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            await WritePlainResponseAsync(stream, 405, "Method Not Allowed", "METHOD NOT ALLOWED");
            return;
        }

        if (request.Path.Equals("/api/check", StringComparison.OrdinalIgnoreCase))
        {
            await HandleApiCheckAsync(stream, request, remote);
            return;
        }

        if (request.Path.StartsWith("/fw/", StringComparison.OrdinalIgnoreCase))
        {
            await HandleFirmwareDownloadAsync(stream, request.Path);
            return;
        }

        if (request.Path.Equals("/", StringComparison.OrdinalIgnoreCase))
        {
            await HandleRootAsync(stream);
            return;
        }

        await WritePlainResponseAsync(stream, 404, "Not Found", "NOT FOUND");
    }

    // =========================================================================================
    // HTTP ENDPOINTS
    // =========================================================================================

    private async Task HandleRootAsync(NetworkStream stream)
    {
        int deviceCount = GetDeviceCountFromDb();
        int firmwareCount;

        lock (_stateLock)
        {
            firmwareCount = _firmwareByVersion.Count;
        }

        BindAddressItem? bind = GetSelectedBindAddress();

        string html =
            "<!doctype html><html><head><meta charset='utf-8'><title>FleetManager</title></head><body>" +
            "<h2>FleetManager</h2>" +
            $"<p>Bind-IP: {(bind is null ? "-" : bind.Address.ToString())}</p>" +
            $"<p>Devices in DB: {deviceCount}</p>" +
            $"<p>Firmware files: {firmwareCount}</p>" +
            "<p>GET /api/check?id=0123&ver=initial.ino</p>" +
            "</body></html>";

        await WriteResponseAsync(
            stream,
            200,
            "OK",
            "text/html; charset=utf-8",
            Encoding.UTF8.GetBytes(html));
    }

    private async Task HandleApiCheckAsync(NetworkStream stream, HttpRequestInfo request, string remote)
    {
        string deviceId = request.Query.TryGetValue("id", out string? id) ? id.Trim() : string.Empty;
        string currentVersion = request.Query.TryGetValue("ver", out string? ver) ? ver.Trim() : string.Empty;

        if (!IsValidDeviceId(deviceId) || string.IsNullOrWhiteSpace(currentVersion))
        {
            await WritePlainResponseAsync(stream, 400, "Bad Request", "BAD REQUEST");
            return;
        }

        ApiCheckResult result = ProcessApiCheck(deviceId, currentVersion, remote);

        Log($"Check {deviceId} von {remote}: current={currentVersion}, reply={result.ResponseBody}");
        _gridReloadNeeded = true;

        await WritePlainResponseAsync(stream, 200, "OK", result.ResponseBody);
    }

    private ApiCheckResult ProcessApiCheck(string deviceId, string currentVersion, string remote)
    {
        string nowUtc = UtcNowText();
        string targetVersion;
        string otaDoneUtc;
        string responseBody = "OK";

        using var connection = OpenDatabaseConnection();
        using var transaction = connection.BeginTransaction();

        DeviceDbState state = EnsureDeviceExistsAndGetState(connection, transaction, deviceId);
        targetVersion = state.TargetVersion;
        otaDoneUtc = state.OtaDoneUtc;

        FirmwareEntry? firmware = null;
        lock (_stateLock)
        {
            if (!string.IsNullOrWhiteSpace(targetVersion))
                _firmwareByVersion.TryGetValue(targetVersion, out firmware);
        }

        if (!string.IsNullOrWhiteSpace(targetVersion) &&
            firmware is not null &&
            !string.Equals(targetVersion, currentVersion, StringComparison.OrdinalIgnoreCase))
        {
            responseBody = $"UPDATE;{targetVersion};/fw/{Uri.EscapeDataString(firmware.FileName)}";
        }

        if (!string.IsNullOrWhiteSpace(targetVersion) &&
            string.Equals(targetVersion, currentVersion, StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrWhiteSpace(otaDoneUtc))
        {
            otaDoneUtc = nowUtc;
        }

        using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = @"
UPDATE devices
SET current_version = $current_version,
    last_contact_utc = $last_contact_utc,
    ota_done_utc = $ota_done_utc
WHERE device_id = $id;";
            update.Parameters.AddWithValue("$current_version", currentVersion);
            update.Parameters.AddWithValue("$last_contact_utc", nowUtc);
            update.Parameters.AddWithValue("$ota_done_utc", otaDoneUtc);
            update.Parameters.AddWithValue("$id", deviceId);
            update.ExecuteNonQuery();
        }

        transaction.Commit();

        return new ApiCheckResult(targetVersion, responseBody);
    }

    private DeviceDbState EnsureDeviceExistsAndGetState(SqliteConnection connection, SqliteTransaction transaction, string deviceId)
    {
        using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = @"
SELECT target_version, ota_done_utc
FROM devices
WHERE device_id = $id;";
            select.Parameters.AddWithValue("$id", deviceId);

            using SqliteDataReader reader = select.ExecuteReader();
            if (reader.Read())
            {
                return new DeviceDbState(
                    reader.IsDBNull(0) ? string.Empty : reader.GetString(0),
                    reader.IsDBNull(1) ? string.Empty : reader.GetString(1));
            }
        }

        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = @"
INSERT OR IGNORE INTO devices (
    device_id,
    current_version,
    target_version,
    target_set_utc,
    last_contact_utc,
    ota_done_utc
)
VALUES (
    $device_id,
    '',
    '',
    '',
    '',
    ''
);";
            insert.Parameters.AddWithValue("$device_id", deviceId);
            insert.ExecuteNonQuery();
        }

        Log($"Neues Device automatisch registriert: {deviceId}");

        return new DeviceDbState(string.Empty, string.Empty);
    }

    private async Task HandleFirmwareDownloadAsync(NetworkStream stream, string requestPath)
    {
        string filePart = requestPath["/fw/".Length..];
        string fileName = Uri.UnescapeDataString(filePart);

        FirmwareEntry? firmware;
        lock (_stateLock)
        {
            _firmwareByFileName.TryGetValue(fileName, out firmware);
        }

        if (firmware is null || !File.Exists(firmware.FullPath))
        {
            await WritePlainResponseAsync(stream, 404, "Not Found", "NOT FOUND");
            return;
        }

        try
        {
            byte[] headerBytes = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\n" +
                $"Content-Type: application/octet-stream\r\n" +
                $"Content-Length: {firmware.SizeBytes}\r\n" +
                $"Connection: close\r\n" +
                $"\r\n");

            await stream.WriteAsync(headerBytes, 0, headerBytes.Length);

            using FileStream fs = new FileStream(
                firmware.FullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                64 * 1024,
                useAsync: true);

            await fs.CopyToAsync(stream);
        }
        catch (Exception ex)
        {
            Log($"Firmware-Transferfehler {firmware.FileName}: {ex.Message}");
        }
    }

    // =========================================================================================
    // HTTP REQUEST PARSING
    // =========================================================================================

    private async Task<HttpRequestInfo?> ReadHttpRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[2048];
        using var ms = new MemoryStream();

        while (true)
        {
            if (ms.Length > MaxHeaderBytes)
                return null;

            int bytesRead;
            try
            {
                bytesRead = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
            }
            catch
            {
                return null;
            }

            if (bytesRead <= 0)
                return null;

            ms.Write(buffer, 0, bytesRead);

            byte[] data = ms.GetBuffer();
            int count = (int)ms.Length;
            int headerEnd = FindHeaderEnd(data, count);
            if (headerEnd >= 0)
            {
                string headerText = Encoding.ASCII.GetString(data, 0, headerEnd);
                return ParseHttpRequest(headerText);
            }
        }
    }

    private static int FindHeaderEnd(byte[] data, int count)
    {
        for (int i = 0; i <= count - 4; i++)
        {
            if (data[i] == '\r' &&
                data[i + 1] == '\n' &&
                data[i + 2] == '\r' &&
                data[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static HttpRequestInfo? ParseHttpRequest(string headerText)
    {
        string[] lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
        if (lines.Length == 0)
            return null;

        string requestLine = lines[0];
        string[] parts = requestLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            return null;

        string method = parts[0].Trim();
        string rawTarget = parts[1].Trim();

        if (!Uri.TryCreate("http://local" + rawTarget, UriKind.Absolute, out Uri? uri))
            return null;

        return new HttpRequestInfo(method, uri.AbsolutePath, ParseQueryString(uri.Query));
    }

    private static Dictionary<string, string> ParseQueryString(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(query))
            return result;

        string work = query.StartsWith("?", StringComparison.Ordinal) ? query[1..] : query;
        if (work.Length == 0)
            return result;

        string[] parts = work.Split('&', StringSplitOptions.RemoveEmptyEntries);
        foreach (string part in parts)
        {
            int idx = part.IndexOf('=');
            if (idx < 0)
            {
                string keyOnly = Uri.UnescapeDataString(part);
                if (!result.ContainsKey(keyOnly))
                    result[keyOnly] = string.Empty;
                continue;
            }

            string key = Uri.UnescapeDataString(part[..idx]);
            string value = Uri.UnescapeDataString(part[(idx + 1)..]);

            if (!result.ContainsKey(key))
                result[key] = value;
        }

        return result;
    }

    private async Task WritePlainResponseAsync(NetworkStream stream, int statusCode, string statusText, string body)
    {
        await WriteResponseAsync(
            stream,
            statusCode,
            statusText,
            "text/plain; charset=utf-8",
            Encoding.UTF8.GetBytes(body));
    }

    private async Task WriteResponseAsync(NetworkStream stream, int statusCode, string statusText, string contentType, byte[] body)
    {
        byte[] headerBytes = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {statusCode} {statusText}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            $"Connection: close\r\n" +
            $"\r\n");

        await stream.WriteAsync(headerBytes, 0, headerBytes.Length);
        if (body.Length > 0)
            await stream.WriteAsync(body, 0, body.Length);
    }

    // =========================================================================================
    // DATABASE
    // =========================================================================================

    private void EnsureDatabase()
    {
        using var connection = OpenDatabaseConnection();

        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = @"
PRAGMA journal_mode = WAL;
PRAGMA synchronous = NORMAL;
PRAGMA busy_timeout = 3000;";
            pragma.ExecuteNonQuery();
        }

        using (var create = connection.CreateCommand())
        {
            create.CommandText = @"
CREATE TABLE IF NOT EXISTS devices (
    device_id TEXT NOT NULL PRIMARY KEY,
    current_version TEXT NOT NULL DEFAULT '',
    target_version TEXT NOT NULL DEFAULT '',
    target_set_utc TEXT NOT NULL DEFAULT '',
    last_contact_utc TEXT NOT NULL DEFAULT '',
    ota_done_utc TEXT NOT NULL DEFAULT ''
);";
            create.ExecuteNonQuery();
        }

        HashSet<string> columns = GetDeviceTableColumns(connection);

        EnsureColumn(connection, columns, "current_version", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, columns, "target_version", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, columns, "target_set_utc", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, columns, "last_contact_utc", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, columns, "ota_done_utc", "TEXT NOT NULL DEFAULT ''");

        bool hasOldLastSeen = columns.Contains("last_seen_utc");
        bool hasOldLastCheck = columns.Contains("last_check_utc");

        if (hasOldLastSeen || hasOldLastCheck)
        {
            string sourceColumn = hasOldLastCheck ? "last_check_utc" : "last_seen_utc";

            using var migrate = connection.CreateCommand();
            migrate.CommandText = $@"
UPDATE devices
SET last_contact_utc = {sourceColumn}
WHERE IFNULL(last_contact_utc, '') = ''
  AND IFNULL({sourceColumn}, '') <> '';";
            migrate.ExecuteNonQuery();
        }
    }

    private static HashSet<string> GetDeviceTableColumns(SqliteConnection connection)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA table_info(devices);";

        using SqliteDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
            result.Add(reader.GetString(1));

        return result;
    }

    private static void EnsureColumn(SqliteConnection connection, HashSet<string> existingColumns, string columnName, string columnSql)
    {
        if (existingColumns.Contains(columnName))
            return;

        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"ALTER TABLE devices ADD COLUMN {columnName} {columnSql};";
        cmd.ExecuteNonQuery();

        existingColumns.Add(columnName);
    }

    private SqliteConnection OpenDatabaseConnection()
    {
        var connection = new SqliteConnection($"Data Source={_dbPath};Pooling=True");
        connection.Open();

        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout = 3000;";
        pragma.ExecuteNonQuery();

        return connection;
    }

    private int GetDeviceCountFromDb()
    {
        using var connection = OpenDatabaseConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM devices;";
        object? result = command.ExecuteScalar();
        return result is null || result == DBNull.Value
            ? 0
            : Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    private List<DeviceRecord> LoadDevicesFromDb()
    {
        using var connection = OpenDatabaseConnection();
        using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT device_id, current_version, target_version, target_set_utc, last_contact_utc, ota_done_utc
FROM devices
ORDER BY device_id COLLATE NOCASE;";

        using SqliteDataReader reader = command.ExecuteReader();

        var list = new List<DeviceRecord>();

        while (reader.Read())
        {
            list.Add(new DeviceRecord(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5)
            ));
        }

        return list;
    }

    private void DeleteDeviceFromDb(string deviceId)
    {
        using var connection = OpenDatabaseConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM devices WHERE device_id = $id;";
        command.Parameters.AddWithValue("$id", deviceId);
        command.ExecuteNonQuery();
    }

    private void AssignTargetVersionInDb(string deviceId, string targetVersion)
    {
        using var connection = OpenDatabaseConnection();
        using var command = connection.CreateCommand();
        command.CommandText = @"
UPDATE devices
SET target_version = $target_version,
    target_set_utc = $target_set_utc,
    ota_done_utc = ''
WHERE device_id = $id;";
        command.Parameters.AddWithValue("$target_version", targetVersion);
        command.Parameters.AddWithValue("$target_set_utc", UtcNowText());
        command.Parameters.AddWithValue("$id", deviceId);
        command.ExecuteNonQuery();
    }

    // =========================================================================================
    // GRID / UI ACTIONS
    // =========================================================================================

    private void ReloadGridFromDatabase()
    {
        string? selectedDeviceId = GetSelectedDeviceId();

        List<DeviceRecord> devices;
        try
        {
            devices = LoadDevicesFromDb();
        }
        catch (Exception ex)
        {
            Log($"Lokale Daten konnten nicht gelesen werden: {ex.Message}");
            return;
        }

        _grid.Rows.Clear();

        foreach (DeviceRecord d in devices)
        {
            int rowIndex = _grid.Rows.Add();
            DataGridViewRow row = _grid.Rows[rowIndex];

            row.Cells["DeviceId"].Value = d.DeviceId;
            row.Cells["CurrentVersion"].Value = string.IsNullOrWhiteSpace(d.CurrentVersion) ? "-" : d.CurrentVersion;
            row.Cells["TargetVersion"].Value = string.IsNullOrWhiteSpace(d.TargetVersion) ? "-" : d.TargetVersion;
            row.Cells["TargetSetUtc"].Value = FormatUtcForUi(d.TargetSetUtc);
            row.Cells["LastContactUtc"].Value = FormatUtcForUi(d.LastContactUtc);

            ApplyRowHighlight(row, d);
        }

        ReselectDeviceRow(selectedDeviceId);
    }

    private void ApplyRowHighlight(DataGridViewRow row, DeviceRecord device)
    {
        row.DefaultCellStyle.BackColor = Color.White;
        row.DefaultCellStyle.SelectionBackColor = Color.FromArgb(0, 120, 215);
        row.DefaultCellStyle.SelectionForeColor = Color.White;

        if (string.IsNullOrWhiteSpace(device.TargetVersion))
            return;

        if (!string.IsNullOrWhiteSpace(device.OtaDoneUtc))
        {
            row.DefaultCellStyle.BackColor = GreenDoneColor;
            row.DefaultCellStyle.SelectionBackColor = GreenDoneSelectionColor;
            return;
        }

        row.DefaultCellStyle.BackColor = OrangePendingColor;
        row.DefaultCellStyle.SelectionBackColor = OrangePendingSelectionColor;
    }

    private string GetSelectedDeviceId()
    {
        if (_grid.SelectedRows.Count == 0)
            return string.Empty;

        return _grid.SelectedRows[0].Cells["DeviceId"].Value?.ToString() ?? string.Empty;
    }

    private void ReselectDeviceRow(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return;

        foreach (DataGridViewRow row in _grid.Rows)
        {
            string rowDeviceId = row.Cells["DeviceId"].Value?.ToString() ?? string.Empty;
            if (string.Equals(rowDeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                row.Selected = true;
                _grid.CurrentCell = row.Cells["DeviceId"];
                return;
            }
        }
    }

    private void Grid_CellContentClick(object? sender, DataGridViewCellEventArgs e)
    {
        if (e.RowIndex < 0 || e.ColumnIndex < 0)
            return;

        string columnName = _grid.Columns[e.ColumnIndex].Name;
        string deviceId = _grid.Rows[e.RowIndex].Cells["DeviceId"].Value?.ToString() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(deviceId))
            return;

        if (columnName == "AssignButton")
        {
            ShowAssignFirmwareDialogForRow(e.RowIndex, deviceId);
            return;
        }

        if (columnName == "DeleteButton")
        {
            DeleteDeviceFromRow(deviceId);
        }
    }

    private void ShowAssignFirmwareDialogForRow(int rowIndex, string deviceId)
    {
        List<FirmwareEntry> firmwareEntries;
        lock (_stateLock)
        {
            firmwareEntries = _firmwareByVersion.Values
                .OrderByDescending(x => x.LastWriteUtc)
                .ThenBy(x => x.VersionKey, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        if (firmwareEntries.Count == 0)
        {
            MessageBox.Show(this, "Im Firmware-Ordner wurde keine .bin-Datei gefunden.", "Keine Firmware vorhanden", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        string currentVersion = _grid.Rows[rowIndex].Cells["CurrentVersion"].Value?.ToString() ?? string.Empty;
        string currentTarget = _grid.Rows[rowIndex].Cells["TargetVersion"].Value?.ToString() ?? string.Empty;
        if (currentTarget == "-")
            currentTarget = string.Empty;

        using var dialog = new FirmwareAssignmentDialog(deviceId, firmwareEntries, currentVersion == "-" ? string.Empty : currentVersion, currentTarget);
        if (dialog.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedVersion))
            return;

        string selectedVersion = dialog.SelectedVersion;

        if (string.Equals(currentTarget, selectedVersion, StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this, "Diese Firmware ist diesem Gerät bereits zugewiesen.", "Keine Änderung", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        lock (_stateLock)
        {
            if (!_firmwareByVersion.ContainsKey(selectedVersion))
            {
                MessageBox.Show(this, "Die ausgewählte Firmware ist nicht mehr verfügbar. Bitte erneut scannen.", "Firmware nicht verfügbar", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
        }

        try
        {
            AssignTargetVersionInDb(deviceId, selectedVersion);
            Log($"Firmware zugewiesen: {deviceId} -> {selectedVersion}");
            _gridReloadNeeded = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Firmware konnte nicht zugewiesen werden:\n{ex.Message}", "Fehler", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void DeleteDeviceFromRow(string deviceId)
    {
        DialogResult result = MessageBox.Show(
            this,
            $"Device '{deviceId}' wirklich löschen?",
            "Bestätigen",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);

        if (result != DialogResult.Yes)
            return;

        try
        {
            DeleteDeviceFromDb(deviceId);
            Log($"Device gelöscht: {deviceId}");
            _gridReloadNeeded = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Device konnte nicht gelöscht werden:\n{ex.Message}", "Fehler", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    // =========================================================================================
    // FIRMWARE
    // =========================================================================================

    private void BrowseFirmwareDirectory()
    {
        using var dialog = new FolderBrowserDialog
        {
            SelectedPath = GetFirmwareDirectory(),
            Description = "Firmware-Ordner auswählen"
        };

        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _firmwareDirTextBox.Text = dialog.SelectedPath;
            RescanFirmware(logIfChanged: true);
            _gridReloadNeeded = true;
        }
    }

    private string GetFirmwareDirectory()
    {
        string path = _firmwareDirTextBox.Text.Trim();
        return string.IsNullOrWhiteSpace(path) ? _defaultFirmwareDir : path;
    }

    private void RescanFirmware(bool logIfChanged)
    {
        string firmwareDir = GetFirmwareDirectory();

        try
        {
            Directory.CreateDirectory(firmwareDir);
        }
        catch (Exception ex)
        {
            Log($"Firmware-Ordner kann nicht erstellt werden: {ex.Message}");
            return;
        }

        var byVersion = new Dictionary<string, FirmwareEntry>(StringComparer.OrdinalIgnoreCase);
        var byFileName = new Dictionary<string, FirmwareEntry>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (string file in Directory.GetFiles(firmwareDir, "*.bin", SearchOption.TopDirectoryOnly))
            {
                string fileName = Path.GetFileName(file);
                string versionKey = Path.GetFileNameWithoutExtension(fileName);

                if (string.IsNullOrWhiteSpace(versionKey))
                    continue;

                var fi = new FileInfo(file);

                var entry = new FirmwareEntry(
                    versionKey,
                    fileName,
                    fi.FullName,
                    fi.Length,
                    fi.LastWriteTimeUtc);

                byVersion[versionKey] = entry;
                byFileName[fileName] = entry;
            }
        }
        catch (Exception ex)
        {
            Log($"Firmware-Scan fehlgeschlagen: {ex.Message}");
            return;
        }

        bool changed;
        lock (_stateLock)
        {
            changed = !FirmwareMapsEqual(_firmwareByVersion, byVersion);
            _firmwareByVersion = byVersion;
            _firmwareByFileName = byFileName;
        }

        if (changed && logIfChanged)
        {
            Log(byVersion.Count == 0
                ? "Keine Firmware-Dateien gefunden"
                : $"Firmware-Dateien erkannt: {string.Join(", ", byVersion.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))}");
        }

        if (changed)
            _gridReloadNeeded = true;
    }

    private static bool FirmwareMapsEqual(Dictionary<string, FirmwareEntry> a, Dictionary<string, FirmwareEntry> b)
    {
        if (a.Count != b.Count)
            return false;

        foreach ((string key, FirmwareEntry valueA) in a)
        {
            if (!b.TryGetValue(key, out FirmwareEntry? valueB))
                return false;

            if (!string.Equals(valueA.FullPath, valueB.FullPath, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!string.Equals(valueA.FileName, valueB.FileName, StringComparison.OrdinalIgnoreCase))
                return false;

            if (valueA.SizeBytes != valueB.SizeBytes)
                return false;

            if (valueA.LastWriteUtc != valueB.LastWriteUtc)
                return false;
        }

        return true;
    }

    // =========================================================================================
    // INFO / LOG / FORMAT
    // =========================================================================================

    private void RefreshInfoLabel()
    {
        int firmwareCount;
        lock (_stateLock)
        {
            firmwareCount = _firmwareByVersion.Count;
        }

        int activeHttp;
        lock (_httpConnLock)
        {
            activeHttp = _activeHttpConnections.Count;
        }

        string bindText = GetSelectedBindAddress()?.Address.ToString() ?? "-";

        _infoLabel.Text =
            $"Bind-IP: {bindText}    " +
            $"HTTP Port: {(int)_httpPortUpDown.Value}    " +
            $"Active HTTP: {activeHttp}    " +
            $"Devices: {GetDeviceCountFromDb()}    " +
            $"Firmware: {firmwareCount}";
    }

    private static string FormatUtcForUi(string utcText)
    {
        if (string.IsNullOrWhiteSpace(utcText))
            return "-";

        if (!DateTime.TryParse(utcText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime dt))
            return utcText;

        return dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    }

    private static string UtcNowText()
    {
        return DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
    }

    private void Log(string message)
    {
        lock (_logLock)
        {
            _pendingLog.Enqueue($"{DateTime.Now:HH:mm:ss.fff}  {message}");
        }
    }

    private void FlushLog()
    {
        while (true)
        {
            string? line;
            lock (_logLock)
            {
                line = _pendingLog.Count > 0 ? _pendingLog.Dequeue() : null;
            }

            if (line is null)
                break;

            _logBox.AppendText(line + Environment.NewLine);
        }
    }

    private static bool IsValidDeviceId(string s)
    {
        if (s.Length != 4)
            return false;

        foreach (char c in s)
        {
            if (c < '0' || c > '9')
                return false;
        }

        return true;
    }

    private static List<BindAddressItem> GetBindableIPv4Addresses()
    {
        var result = new List<BindAddressItem>();

        foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up)
                continue;

            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            IPInterfaceProperties props;
            try
            {
                props = ni.GetIPProperties();
            }
            catch
            {
                continue;
            }

            foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork)
                    continue;

                if (IPAddress.IsLoopback(ua.Address))
                    continue;

                result.Add(new BindAddressItem(ua.Address, ni.Name));
            }
        }

        return result
            .GroupBy(x => x.Address.ToString(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(x => x.Address.ToString(), StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}