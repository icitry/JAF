using System;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace JAF
{
    internal sealed class ReaderProfilesForm : Form
    {
        private readonly DataGridView profiles = new DataGridView();
        private readonly string file;
        public ReaderProfilesForm(string dataRoot)
        {
            SuspendLayout();
            Text = "Reader profiles";
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Segoe UI", 10);
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false;
            MaximizeBox = false;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            file = Path.Combine(dataRoot, "control", "reader-profiles.ini");
            var layout = new TableLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                Padding = new Padding(15),
                MinimumSize = new Size(570, 0)
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            profiles.Dock = DockStyle.Fill;
            profiles.MinimumSize = new Size(0, 260);
            profiles.Margin = new Padding(0, 0, 0, 12);
            profiles.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells;
            profiles.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
            profiles.AllowUserToAddRows = true;
            profiles.AllowUserToDeleteRows = true;
            profiles.RowHeadersVisible = false;
            profiles.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            profiles.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            profiles.MultiSelect = false;
            profiles.Columns.Add("app", "App");
            var view = new DataGridViewComboBoxColumn
            {
                Name = "view",
                HeaderText = "View",
                FillWeight = 45
            };
            view.Items.AddRange("text", "image", "audio", "video", "source");
            profiles.Columns.Add(view);
            var role = new DataGridViewComboBoxColumn
            {
                Name = "role",
                HeaderText = "Role",
                FillWeight = 45
            };
            role.Items.AddRange("Reader", "Inspector");
            role.DefaultCellStyle.NullValue = "Reader";
            profiles.Columns.Add(role);
            layout.Controls.Add(profiles, 0, 0);
            if (File.Exists(file))
            {
                foreach (string line in File.ReadAllLines(file))
                {
                    int separator = line.IndexOf('=');
                    if (separator > 0)
                    {
                        string[] values = line.Substring(separator + 1).Trim().Split('|');
                        if (Array.IndexOf(new[] { "text", "image", "audio", "video", "source" }, values[0]) >= 0)
                        {
                            profiles.Rows.Add(line.Substring(0, separator), values[0],
                                values.Length > 1 && values[1] == "inspector" ? "Inspector" : "Reader");
                        }
                    }
                }
            }
            else
            {
                profiles.Rows.Add("notepad.exe", "text", "Reader");
                profiles.Rows.Add("mspaint.exe", "image", "Reader");
                profiles.Rows.Add("vlc.exe", "video", "Reader");
                profiles.Rows.Add("audacity.exe", "audio", "Reader");
            }

            AddCompilerDefaults();
            var buttons = new TableLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Dock = DockStyle.Fill,
                ColumnCount = 4,
                RowCount = 1,
                Margin = Padding.Empty
            };
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var add = new Button
            {
                Text = "Add app",
                AutoSize = true,
                MinimumSize = new Size(100, 32),
                Margin = new Padding(0, 0, 10, 0)
            };
            add.Click += delegate
            {
                using (var dialog = new OpenFileDialog
                {
                    Filter = "Applications|*.exe",
                    Title = "App"
                }

                )
                {
                    if (dialog.ShowDialog(this) == DialogResult.OK)
                    {
                        profiles.Rows.Add(dialog.FileName, "text", "Reader");
                    }
                }
            };
            buttons.Controls.Add(add, 0, 0);
            var remove = new Button
            {
                Text = "Remove",
                AutoSize = true,
                MinimumSize = new Size(100, 32),
                Margin = new Padding(0, 0, 10, 0)
            };
            remove.Click += delegate
            {
                if (profiles.CurrentRow != null && !profiles.CurrentRow.IsNewRow)
                {
                    profiles.Rows.Remove(profiles.CurrentRow);
                }
            };
            buttons.Controls.Add(remove, 1, 0);
            var save = new Button
            {
                Text = "Save",
                AutoSize = true,
                MinimumSize = new Size(100, 32),
                Margin = Padding.Empty
            };
            save.Click += delegate
            {
                try
                {
                    Save();
                    DialogResult = DialogResult.OK;
                    Close();
                }
                catch (Exception error)
                {
                    MessageBox.Show(this, error.Message, "Reader profiles");
                }
            };
            buttons.Controls.Add(save, 3, 0);
            layout.Controls.Add(buttons, 0, 1);
            Controls.Add(layout);
            ResumeLayout(true);
        }

        private void AddCompilerDefaults()
        {
            foreach (string app in new[] { "cl.exe", "c1.exe", "c1xx.exe", "gcc.exe", "g++.exe",
                "cc1.exe", "cc1plus.exe", "cpp.exe", "clang.exe", "clang++.exe", "clang-cl.exe" })
            {
                bool present = false;
                foreach (DataGridViewRow row in profiles.Rows)
                {
                    string configured = Convert.ToString(row.Cells[0].Value).Replace('/', '\\');
                    configured = configured.Substring(configured.LastIndexOf('\\') + 1);
                    if (String.Equals(configured, app, StringComparison.OrdinalIgnoreCase))
                    {
                        present = true;
                        break;
                    }
                }
                if (!present)
                {
                    profiles.Rows.Add(app, "source", "Reader");
                }
            }
        }

        private void Save()
        {
            profiles.EndEdit();
            var text = new StringBuilder("# JAF reader profiles v2\r\n");
            foreach (DataGridViewRow row in profiles.Rows)
            {
                if (row.IsNewRow)
                {
                    continue;
                }

                string app = Convert.ToString(row.Cells[0].Value).Trim();
                string view = Convert.ToString(row.Cells[1].Value);
                if (app.Length == 0 || app.IndexOfAny(new[] { '\r', '\n', '=', '[', ']', '|' }) >= 0 || Array.IndexOf(new[] { "text", "image", "audio", "video", "source" }, view) < 0)
                {
                    throw new IOException("Choose an app and a view for each row.");
                }

                string role = Convert.ToString(row.Cells[2].Value);
                if (role.Length == 0)
                {
                    role = "Reader";
                }
                if (role != "Reader" && role != "Inspector")
                {
                    throw new IOException("Choose Reader or Inspector for each app.");
                }
                text.Append(app).Append('=').Append(view).Append('|').Append(role.ToLowerInvariant()).Append("\r\n");
            }

            AppStore.CheckAncestors(file);
            if (File.Exists(file) && (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException("Profile file is a reparse point.");
            }

            string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, text.ToString(), new UTF8Encoding(false));
                if (File.Exists(file))
                {
                    File.Replace(temp, file, null);
                }
                else
                {
                    File.Move(temp, file);
                }
            }
            finally
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
        }
    }
}
