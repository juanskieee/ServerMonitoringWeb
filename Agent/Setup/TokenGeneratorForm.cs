using System.Drawing;
using System.Security.Cryptography;

namespace ServerMonitoringAgent;

internal sealed class TokenGeneratorForm : Form
{
    private readonly TextBox _token = new() { ReadOnly = true, UseSystemPasswordChar = true, Dock = DockStyle.Top };

    internal TokenGeneratorForm()
    {
        Text = "Generate agent token";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(500, 220);
        Font = new Font("Segoe UI", 10);
        var layout = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, Padding = new Padding(16),
            FlowDirection = FlowDirection.TopDown, WrapContents = false
        };
        layout.Controls.Add(new Label { Text = "Generate one unique token per server.", AutoSize = true });
        _token.Width = 455;
        layout.Controls.Add(_token);
        var show = new CheckBox { Text = "Show token privately", AutoSize = true };
        show.CheckedChanged += (_, _) => _token.UseSystemPasswordChar = !show.Checked;
        layout.Controls.Add(show);
        var buttons = new FlowLayoutPanel { AutoSize = true };
        var generate = new Button { Text = "Generate new", AutoSize = true };
        var copy = new Button { Text = "Copy token", AutoSize = true };
        generate.Click += (_, _) => { _token.Text = CreateToken(); show.Checked = false; };
        copy.Click += (_, _) =>
        {
            if (MessageBox.Show(this, "Copy this secret to the clipboard? Use only a private session; clipboard history or synchronization can retain it. Clear the clipboard/history after use.", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            try { Clipboard.SetText(_token.Text); }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                MessageBox.Show(this, "Clipboard unavailable. Retry or use the private reveal option.", Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            MessageBox.Show(this, "Token copied. Use the same value in the host AgentTokens entry and private setupsettings.json. Never post it publicly.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
        };
        buttons.Controls.AddRange(new Control[] { generate, copy });
        layout.Controls.Add(buttons);
        layout.Controls.Add(new Label
        {
            Text = "Generation does not register a server, edit files or retrieve existing secrets.",
            AutoSize = true, MaximumSize = new Size(455, 0)
        });
        Controls.Add(layout);
        _token.Text = CreateToken();
    }

    private static string CreateToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
}
