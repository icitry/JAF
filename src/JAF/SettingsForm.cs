using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace JAF
{
    internal sealed class SettingsForm : Form
    {
        private readonly TrayContext context;
        private readonly TextBox path = new TextBox();
        private readonly Label state = new Label();
        private readonly Button browse = new Button();
        private readonly Button start = new Button();
        private readonly Button stop = new Button();
        private readonly Button reset = new Button();
        private readonly Button open = new Button();
        private string savedPath;
        public SettingsForm(TrayContext owner)
        {
            context = owner;
            Text = "JAF";
            ClientSize = new Size(640, 140);
            Font = new Font("Segoe UI", 10);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            HelpButton = true;
            HelpButtonClicked += delegate (object sender, System.ComponentModel.CancelEventArgs e)
            {
                e.Cancel = true;
                MessageBox.Show(this, "JAF\nWinFsp - Windows File System Proxy\nCopyright (C) Bill Zissimopoulos\nhttps://github.com/winfsp/winfsp", "JAF");
            };
            Controls.Add(new Label { Text = "File", Left = 15, Top = 19, AutoSize = true });
            path.SetBounds(60, 15, 520, 28);
            path.Text = savedPath = owner.Owner.PublicFilePath;
            Controls.Add(path);
            browse.Text = "…";
            browse.SetBounds(590, 14, 35, 30);
            browse.Click += delegate
            {
                using (var dialog = new SaveFileDialog
                {
                    Title = "File",
                    Filter = "All files|*.*",
                    AddExtension = false,
                    OverwritePrompt = false,
                    CheckPathExists = true,
                    FileName = Path.GetFileName(path.Text),
                    InitialDirectory = Path.GetDirectoryName(owner.Owner.PublicFilePath)
                }

                )
                {
                    if (dialog.ShowDialog(this) == DialogResult.OK)
                    {
                        path.Text = dialog.FileName;
                        ApplyPath();
                    }
                }
            };
            Controls.Add(browse);
            path.Validated += delegate
            {
                if (path.Enabled)
                {
                    ApplyPath();
                }
            };
            FormClosing += delegate (object sender, FormClosingEventArgs e)
            {
                if (e.CloseReason == CloseReason.UserClosing && path.Enabled && !ApplyPath())
                {
                    e.Cancel = true;
                }
            };
            Button[] buttons =
            {
                start,
                stop,
                reset
            };
            string[] names =
            {
                "Start",
                "Stop",
                "Reset"
            };
            string[] commands =
            {
                "start",
                "stop",
                "reset"
            };
            for (int i = 0; i < buttons.Length; i++)
            {
                string command = commands[i];
                buttons[i].Text = names[i];
                buttons[i].SetBounds(15 + i * 90, 60, 80, 32);
                buttons[i].Click += delegate
                {
                    if (command != "start" || ApplyPath())
                    {
                        Run(command);
                    }
                };
                Controls.Add(buttons[i]);
            }

            var profiles = new Button
            {
                Text = "Reader profiles",
                Left = 285,
                Top = 60,
                Width = 165,
                Height = 32
            };
            profiles.Click += delegate
            {
                using (var form = new ReaderProfilesForm(owner.Owner.DataRoot))
                {
                    form.ShowDialog(this);
                }
            };
            Controls.Add(profiles);
            var personality = new Button
            {
                Text = "Commentary",
                Left = 460,
                Top = 60,
                Width = 165,
                Height = 32
            };
            personality.Click += delegate
            {
                using (var form = new PersonalityForm(owner.Owner.Storage, owner.LocalServer))
                {
                    form.ShowDialog(this);
                }
            };
            Controls.Add(personality);
            open.Text = "Open as";
            open.SetBounds(15, 100, 95, 28);
            var formats = new ContextMenuStrip();
            string[] labels = { "Text", "Paint (editable)", "Picture (read-only)", "Audio", "Video" };
            string[] openCommands = { "notepad", "paint", "image", "audio", "video" };
            for (int i = 0; i < labels.Length; ++i)
            {
                string command = openCommands[i];
                formats.Items.Add(labels[i], null, delegate { Run(command); });
            }
            open.ContextMenuStrip = formats;
            open.Click += delegate { formats.Show(open, new Point(0, open.Height)); };
            Disposed += delegate { formats.Dispose(); };
            Controls.Add(open);
            state.SetBounds(125, 104, 500, 25);
            Controls.Add(state);
            UpdateState();
        }

        private bool ApplyPath()
        {
            try
            {
                if (path.Text != savedPath)
                {
                    context.Owner.SetPublicFilePath(path.Text);
                    path.Text = savedPath = context.Owner.PublicFilePath;
                }

                return true;
            }
            catch (Exception error)
            {
                MessageBox.Show(this, error.Message, "JAF", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
        }

        private void Run(string command)
        {
            try
            {
                string result = context.Dispatch(command);
                if (result != "ok" && result != "accepted")
                {
                    MessageBox.Show(this, result, "JAF");
                }
            }
            catch (Exception error)
            {
                MessageBox.Show(this, error.Message, "JAF");
            }
        }

        public void UpdateState()
        {
            var item = context.Owner.Snapshot();
            bool running = item.HostPid != 0;
            path.Enabled = browse.Enabled = !item.Busy && !running;
            start.Enabled = !item.Busy && !running;
            stop.Enabled = !item.Busy && running;
            reset.Enabled = !item.Busy && item.Phase == "running";
            open.Enabled = !item.Busy && item.Phase == "running";
            state.Text = Char.ToUpperInvariant(item.Phase[0]) + item.Phase.Substring(1);
            string current = context.Owner.PublicFilePath;
            if (current != savedPath)
            {
                path.Text = savedPath = current;
            }
        }
    }
}
