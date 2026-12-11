// Card.cs — the Claude API key dialog. (The old Ctrl+M dashboard was replaced by MiloBar.)
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Milo
{
    /// <summary>Where your Claude API key goes in. Milo encrypts it with your Windows account (DPAPI) and never shows it again.</summary>
    public class KeyDialog : Form
    {
        public string Key { get; private set; }
        public bool Remove { get; private set; }

        public KeyDialog(bool hasKey, IChatProvider provider)
        {
            Text = "Milo · " + provider.DisplayName + " API key"; FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen; TopMost = true; AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink; Padding = new Padding(14);
            var panel = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
            panel.Controls.Add(new Label
            {
                AutoSize = true, MaximumSize = new Size(420, 0),
                Text = "Paste an API key from " + provider.KeyConsole + ".\n" +
                       "API usage is billed separately from any chat subscription (a briefing costs a fraction of a cent).\n\n" +
                       "Milo encrypts the key with your Windows account and only sends " + provider.DisplayName + " what the card shows you " +
                       "(repo names, counts, times) plus your questions — never file contents."
            });
            var box = new TextBox { Width = 420, UseSystemPasswordChar = true };
            if (hasKey) box.Text = "";
            panel.Controls.Add(box);
            var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true };
            var save = new Button { Text = "Save", DialogResult = DialogResult.OK };
            save.Click += delegate { Key = box.Text; };
            buttons.Controls.Add(save);
            if (hasKey)
            {
                var rm = new Button { Text = "Remove key", DialogResult = DialogResult.OK, AutoSize = true };
                rm.Click += delegate { Remove = true; };
                buttons.Controls.Add(rm);
            }
            buttons.Controls.Add(new Button { Text = "Cancel", DialogResult = DialogResult.Cancel });
            panel.Controls.Add(buttons);
            Controls.Add(panel);
            AcceptButton = save;
        }
    }
}
