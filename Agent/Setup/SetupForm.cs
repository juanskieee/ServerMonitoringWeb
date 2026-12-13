using System.Drawing;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ServerMonitoringAgent;

internal sealed class SetupForm : Form
{
    private readonly ComboBox _servers = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top };
    private readonly Label _status = new() { AutoSize = true, MaximumSize = new Size(450, 0), Text = "Load your private setup configuration." };
    private readonly Button _install = new() { Text = "Install / Update", AutoSize = true, Enabled = false };
    private readonly Button _load = new() { Text = "Load configuration", AutoSize = true };
    private readonly Button _generate = new() { Text = "Generate token", AutoSize = true };
    private readonly Button _remove = new() { Text = "Uninstall", AutoSize = true };
    private Dictionary<string, string> _tokens = new(StringComparer.OrdinalIgnoreCase);
    private string _baseUrl = "";
    private bool _busy;

    internal SetupForm()
    {
        Text = "Server Monitoring Agent Setup";
        Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(510, 310);
        MinimumSize = new Size(530, 350);
        Font = new Font("Segoe UI", 10);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(24), ColumnCount = 1, RowCount = 7 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(new Label { Text = "Server Monitoring Agent", Font = new Font(Font, FontStyle.Bold), AutoSize = true }, 0, 0);
        layout.Controls.Add(new Label { Text = "Select the server you are installing on.", AutoSize = true, Margin = new Padding(0, 12, 0, 6) }, 0, 1);
        layout.Controls.Add(_servers, 0, 2);
        var tools = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false };
        tools.Controls.AddRange(new Control[] { _load, _generate });
        layout.Controls.Add(tools, 0, 3);
        layout.Controls.Add(_status, 0, 4);
        layout.Controls.Add(new Label { Text = "Administrator approval required. Verify dashboard readings after setup.", AutoSize = true, MaximumSize = new Size(450, 0) }, 0, 5);
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        buttons.Controls.AddRange(new Control[] { _install, _remove });
        layout.Controls.Add(buttons, 0, 6);
        Controls.Add(layout);
        _generate.Click += (_, _) =>
        {
            using var generator = new TokenGeneratorForm();
            generator.ShowDialog(this);
        };
        _load.Click += (_, _) =>
        {
            using var picker = new OpenFileDialog { Filter = "Private setup configuration (*.json)|*.json", CheckFileExists = true };
            if (picker.ShowDialog(this) == DialogResult.OK) LoadConfiguration(picker.FileName);
        };
        _install.Click += async (_, _) =>
        {
            if (_servers.SelectedItem is not string id || !_tokens.TryGetValue(id, out var token)) return;
            if (MessageBox.Show(this, $"Install or update the monitoring agent for {id} on this computer? Confirm this is the correct server and the package is approved.", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            await RunOperation(() => ServiceInstaller.Install(id, _baseUrl, token));
        };
        _remove.Click += async (_, _) =>
        {
            if (MessageBox.Show(this, "Remove the local monitoring service? Its private configuration and executable will be removed after the service stops. Coordinate host token revocation separately.", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                await RunOperation(ServiceInstaller.Remove);
        };
        FormClosing += (_, e) => { if (_busy) e.Cancel = true; };
        var localConfig = Path.Combine(AppContext.BaseDirectory, "setupsettings.json");
        Shown += (_, _) =>
        {
            if (File.Exists(localConfig)) LoadConfiguration(localConfig);
            else ShowResult("Configuration needed", "setupsettings.json was not found next to the executable. Edit or load your private configuration to install. Uninstall remains available.", MessageBoxIcon.Warning);
        };
    }

    private void LoadConfiguration(string path)
    {
        _install.Enabled = false;
        _servers.Items.Clear();
        _tokens.Clear();
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            var url = doc.RootElement.GetProperty("WebsiteBaseUrl").GetString()?.TrimEnd('/');
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != "http" && uri.Scheme != "https") ||
                uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
                throw new InvalidDataException();
            if (uri.IdnHost.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase))
            {
                ShowResult("Website URL required", "Replace the placeholder WebsiteBaseUrl in setupsettings.json with the actual monitoring website URL, then load the configuration again.", MessageBoxIcon.Error);
                return;
            }
            var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in doc.RootElement.GetProperty("AgentTokens").EnumerateObject())
            {
                var value = entry.Value.GetString();
                if (!Regex.IsMatch(entry.Name, @"^[A-Za-z0-9_-]{1,64}$")) throw new InvalidDataException();
                if (value is null || value.Length != 64 || !value.All(Uri.IsHexDigit)) continue;
                tokens.Add(entry.Name, value);
            }
            if (tokens.Count == 0 || tokens.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != tokens.Count)
                throw new InvalidDataException();
            _tokens = tokens;
            _baseUrl = url!;
            foreach (var id in tokens.Keys.OrderBy(id => id)) _servers.Items.Add(id);
            _servers.SelectedIndex = -1;
            _servers.SelectedIndexChanged -= SelectionChanged;
            _servers.SelectedIndexChanged += SelectionChanged;
            _status.Text = "Configuration loaded. Select the correct server. Only its secret will be installed.";
        }
        catch
        {
            ShowResult("Configuration error", "Invalid setupsettings.json. Enter a valid website URL and at least one unique 64-character hexadecimal token. No tokens are displayed.", MessageBoxIcon.Error);
        }
    }

    private void ShowResult(string title, string message, MessageBoxIcon icon)
    {
        _status.Text = message;
        MessageBox.Show(this, message, title, MessageBoxButtons.OK, icon);
    }

    private void SelectionChanged(object? sender, EventArgs e) => _install.Enabled = !_busy && _servers.SelectedItem is string;

    private async Task RunOperation(Func<string> operation)
    {
        _busy = true;
        _install.Enabled = _load.Enabled = _generate.Enabled = _remove.Enabled = _servers.Enabled = false;
        _status.Text = "Working... Do not close setup.";
        try
        {
            var result = await Task.Run(operation);
            ShowResult("Operation completed", result, MessageBoxIcon.Information);
        }
        catch (SetupException ex)
        {
            ShowResult("Setup failed", ex.Message, MessageBoxIcon.Error);
        }
        catch (Exception ex)
        {
            ShowResult("Setup failed", ServiceInstaller.DescribeError(ex) + " Inspect the local installation before retrying.", MessageBoxIcon.Error);
        }
        finally
        {
            _busy = false;
            _load.Enabled = _generate.Enabled = _remove.Enabled = _servers.Enabled = true;
            SelectionChanged(null, EventArgs.Empty);
        }
    }
}
