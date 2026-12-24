using System.Drawing;
using System.Windows.Forms;

namespace DisplacerLlama;

public sealed class ConsoleForm : Form
{
    private readonly AppLog _log;
    private readonly TextBox _box;
    private readonly System.Windows.Forms.Timer _refresh;
    private string _last = "";

    public ConsoleForm(AppLog log)
    {
        _log = log;
        Text = "displacer_llama — log";
        Size = new Size(900, 540);
        MinimumSize = new Size(600, 300);
        StartPosition = FormStartPosition.CenterScreen;
        _box = new TextBox
        {
            Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
            ScrollBars = ScrollBars.Vertical, WordWrap = false, BorderStyle = BorderStyle.None,
            Font = new Font("Consolas", 9f), BackColor = Color.Black, ForeColor = Color.LightGray,
        };
        Controls.Add(_box);
        _refresh = new System.Windows.Forms.Timer { Interval = 500 };
        _refresh.Tick += (_, _) =>
        {
            var text = _log.GetText();
            if (text != _last)
            {
                _last = text;
                _box.Text = text;
                _box.SelectionStart = text.Length;
                _box.ScrollToCaret();
            }
        };
        _refresh.Start();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _refresh.Stop();
        base.OnFormClosing(e);
    }
}
