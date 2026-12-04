using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace JAF
{
    internal sealed class PersonalityForm : Form
    {
        private readonly AppStore store;
        private readonly LocalOllama local;
        private readonly ComboBox mode = new ComboBox();
        private readonly ComboBox model = new ComboBox();
        private readonly TextBox server = new TextBox();
        private readonly Label status = new Label();
        private readonly Label downloadInfo = new Label();
        private readonly Label serverLabel = new Label();
        private readonly Button download = new Button();
        private readonly Button test = new Button();
        private readonly Button save = new Button();
        private readonly Button cancel = new Button();
        private readonly Button advanced = new Button();
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        private List<string> installed = new List<string>();
        private CancellationTokenSource operation;
        private CancellationTokenSource scan;
        private bool working;
        private bool scanning;
        private bool expanded;
        private bool released;
        private bool awaitingInstaller;
        private bool serverAvailable;
        private int scanVersion;
        private string desired;
        private string pendingModel = "";
        private DateTime nextScan = DateTime.MinValue;
        private DateTime statusUntil = DateTime.MinValue;
        public PersonalityForm(AppStore storage, LocalOllama runtime)
        {
            store = storage;
            local = runtime;
            local.Acquire();
            var options = PersonalityOptions.Load(store);
            desired = options.Model;
            SuspendLayout();
            Text = "Commentary";
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Segoe UI", 10);
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            var layout = new TableLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 7,
                Padding = new Padding(15),
                MinimumSize = new Size(570, 0)
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int row = 0; row < layout.RowCount; row++)
            {
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            }
            layout.Controls.Add(new Label { Text = "Mode", AutoSize = true, Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 6, 12, 6) }, 0, 0);
            mode.Dock = DockStyle.Fill;
            mode.Margin = new Padding(0, 5, 0, 5);
            mode.DropDownStyle = ComboBoxStyle.DropDownList;
            mode.Items.AddRange(new object[] { "Classic", "Local model" });
            mode.SelectedIndex = options.Enabled ? 1 : 0;
            layout.Controls.Add(mode, 1, 0);
            layout.Controls.Add(new Label { Text = "Model", AutoSize = true, Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 6, 12, 6) }, 0, 1);
            model.Dock = DockStyle.Fill;
            model.Margin = new Padding(0, 5, 0, 5);
            model.DropDownStyle = ComboBoxStyle.DropDownList;
            layout.Controls.Add(model, 1, 1);
            download.AutoSize = true;
            download.MinimumSize = new Size(0, 32);
            download.Dock = DockStyle.Fill;
            download.Margin = new Padding(0, 5, 0, 5);
            download.Click += delegate
            {
                Download();
            };
            layout.Controls.Add(download, 1, 2);
            downloadInfo.AutoSize = true;
            downloadInfo.MaximumSize = new Size(450, 0);
            downloadInfo.Dock = DockStyle.Fill;
            downloadInfo.Margin = new Padding(0, 2, 0, 5);
            layout.Controls.Add(downloadInfo, 1, 3);
            status.AutoSize = true;
            status.MaximumSize = new Size(450, 0);
            status.MinimumSize = new Size(0, 44);
            status.Dock = DockStyle.Fill;
            status.Margin = new Padding(0, 5, 0, 5);
            layout.Controls.Add(status, 1, 4);
            serverLabel.Text = "Server";
            serverLabel.AutoSize = true;
            serverLabel.Anchor = AnchorStyles.Left;
            serverLabel.Margin = new Padding(0, 6, 12, 6);
            server.Dock = DockStyle.Fill;
            server.Margin = new Padding(0, 5, 0, 5);
            server.Text = options.Server;
            server.Visible = serverLabel.Visible = false;
            layout.Controls.Add(serverLabel, 0, 5);
            layout.Controls.Add(server, 1, 5);
            var buttons = new TableLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Dock = DockStyle.Fill,
                ColumnCount = 5,
                RowCount = 1,
                Margin = new Padding(0, 10, 0, 0)
            };
            for (int column = 0; column < 5; column++)
            {
                buttons.ColumnStyles.Add(new ColumnStyle(column == 3 ? SizeType.Percent : SizeType.AutoSize,
                    column == 3 ? 100 : 0));
            }
            var actions = new[] { advanced, test, cancel, save };
            for (int index = 0; index < actions.Length; index++)
            {
                actions[index].AutoSize = true;
                actions[index].MinimumSize = new Size(90, 32);
                actions[index].Margin = new Padding(0, 0, index == 3 ? 0 : 10, 0);
                buttons.Controls.Add(actions[index], index == 3 ? 4 : index, 0);
            }
            advanced.Text = "Advanced";
            advanced.Click += delegate
            {
                expanded = !expanded;
                server.Visible = serverLabel.Visible = expanded;
            };
            test.Text = "Test";
            test.Click += delegate
            {
                Test();
            };
            cancel.Text = "Cancel";
            cancel.Click += delegate
            {
                if (operation != null)
                {
                    operation.Cancel();
                }
            };
            save.Text = "Save";
            save.Click += delegate
            {
                SaveOptions();
            };
            layout.Controls.Add(buttons, 0, 6);
            layout.SetColumnSpan(buttons, 2);
            Controls.Add(layout);
            Choices();
            UpdateControls();
            DescribeChoice();
            server.TextChanged += delegate
            {
                CancelScan();
                serverAvailable = false;
                installed.Clear();
                Choices();
                DescribeChoice();
                nextScan = DateTime.MinValue;
            };
            mode.SelectedIndexChanged += delegate
            {
                pendingModel = "";
                CancelScan();
                DescribeChoice();
                UpdateControls();
                if (mode.SelectedIndex == 1)
                {
                    Discover(true);
                }
            };
            model.SelectedIndexChanged += delegate
            {
                var item = Choice();
                if (item != null)
                {
                    desired = item.Id;
                }

                pendingModel = "";
                DescribeChoice();
                UpdateControls();
            };
            Shown += delegate
            {
                if (mode.SelectedIndex == 1)
                {
                    Discover(true);
                }
            };
            timer.Interval = 1500;
            timer.Tick += delegate
            {
                if (working || mode.SelectedIndex != 1)
                {
                    return;
                }

                if (awaitingInstaller && (LocalOllama.FindRuntime().Length != 0 || serverAvailable))
                {
                    awaitingInstaller = false;
                    string selected = pendingModel;
                    pendingModel = "";
                    Choices();
                    if (selected.Length != 0)
                    {
                        desired = selected;
                        Choices();
                        Download();
                        return;
                    }

                    DescribeChoice();
                    Discover(true);
                    return;
                }

                if (DateTime.UtcNow >= nextScan && !scanning && (LocalOllama.FindRuntime().Length != 0 || !LocalModels.IsOllama(server.Text) || awaitingInstaller))
                {
                    Discover(true);
                }

                if (DateTime.UtcNow < statusUntil || scanning || Choice() == null || Choice().Runtime || !Choice().Installed)
                {
                    return;
                }

                try
                {
                    var saved = PersonalityOptions.Load(store);
                    if (!saved.Enabled || saved.Server != server.Text.Trim() || saved.Model != Choice().Id)
                    {
                        return;
                    }

                    var item = store.Load<PersonalityStatus>("personality-status.json");
                    if (item != null && item.Token == saved.Token)
                    {
                        status.Text = item.State == "Ready" ? "Ready (" + item.InferenceMs + " ms)" : item.State;
                    }
                }
                catch
                {
                }
            };
            timer.Start();
            ResumeLayout(true);
        }

        private ModelChoice Choice()
        {
            return model.SelectedItem as ModelChoice;
        }

        private PersonalityOptions Options()
        {
            return new PersonalityOptions
            {
                Enabled = mode.SelectedIndex == 1,
                Server = server.Text.Trim(),
                Model = Choice() == null ? LocalModels.Recommended : Choice().Id,
                Speech = true
            };
        }

        private void Choices()
        {
            var selected = desired;
            model.Items.Clear();
            var entries = ModelCatalog.Available(installed);
            foreach (var entry in entries)
            {
                if (entry.Runtime && serverAvailable)
                {
                    entry.Installed = true;
                }
            }

            model.Items.AddRange(entries);
            int index = 1;
            for (int i = 0; i < model.Items.Count; i++)
            {
                if (((ModelChoice)model.Items[i]).Id == selected)
                {
                    index = i;
                }
            }

            model.SelectedIndex = index;
            desired = Choice().Id;
            UpdateControls();
        }

        private void DescribeChoice()
        {
            if (mode.SelectedIndex != 1)
            {
                status.Text = "Classic";
                return;
            }

            var item = Choice();
            if (item == null)
            {
                return;
            }

            if (item.Runtime)
            {
                status.Text = item.Installed ? "Ollama ready. Choose a model." : "Download Ollama, then complete its installer.";
            }
            else
            {
                status.Text = item.Installed ? "Installed. Choose Test or Save." : "Press Download to install this model.";
            }

            statusUntil = DateTime.UtcNow.AddSeconds(10);
        }

        private void UpdateControls()
        {
            bool enabled = mode.SelectedIndex == 1;
            var item = Choice();
            mode.Enabled = !working;
            model.Enabled = server.Enabled = advanced.Enabled = enabled && !working;
            cancel.Visible = working;
            download.Enabled = enabled && !working && item != null && !item.Installed;
            download.Text = "Download";
            downloadInfo.Visible = false;
            if (enabled && item != null && item.Bytes > 0)
            {
                bool includeRuntime = !item.Runtime && LocalModels.IsOllama(server.Text) &&
                    !serverAvailable && LocalOllama.FindRuntime().Length == 0;
                long bytes = item.Bytes + (includeRuntime ? RuntimeInstaller.Bytes : 0);
                download.Text = "Download (~" + ModelCatalog.Size(bytes) +
                    (includeRuntime ? ", incl. Ollama)" : ")");
                if (includeRuntime)
                {
                    downloadInfo.Text = "Model ~" + ModelCatalog.Size(item.Bytes) +
                        " + Ollama ~" + ModelCatalog.Size(RuntimeInstaller.Bytes);
                    downloadInfo.Visible = true;
                }
            }

            test.Enabled = enabled && !working && item != null && !item.Runtime && item.Installed;
            save.Enabled = !working && (!enabled || test.Enabled);
        }

        private void Ui(Action action)
        {
            if (IsDisposed || !IsHandleCreated)
            {
                return;
            }

            try
            {
                BeginInvoke(new Action(delegate
                {
                    if (!IsDisposed)
                    {
                        action();
                    }
                }));
            }
            catch (InvalidOperationException)
            {
            }
        }

        private void CancelScan()
        {
            scanVersion++;
            if (scan != null)
            {
                scan.Cancel();
                scan = null;
            }

            scanning = false;
        }

        private void Work(string stage, Func<CancellationToken, string> action, Action complete)
        {
            if (working)
            {
                return;
            }

            CancelScan();
            working = true;
            operation = new CancellationTokenSource();
            var pending = operation;
            UpdateControls();
            Task.Factory.StartNew(delegate
            {
                try
                {
                    return action(pending.Token);
                }
                catch (Exception error)
                {
                    return pending.IsCancellationRequested ? "Cancelled." : LocalModels.Explain(error, stage);
                }
            }).ContinueWith(task =>
            {
                if (IsDisposed)
                {
                    pending.Dispose();
                    return;
                }

                Ui(delegate
                {
                    working = false;
                    operation = null;
                    pending.Dispose();
                    nextScan = DateTime.UtcNow.AddSeconds(8);
                    statusUntil = DateTime.UtcNow.AddSeconds(15);
                    complete();
                    if (!IsDisposed)
                    {
                        status.Text = task.Result;
                        UpdateControls();
                    }
                });
            });
        }

        private void Discover(bool start)
        {
            if (working || scanning || mode.SelectedIndex != 1)
            {
                return;
            }

            scanning = true;
            nextScan = DateTime.UtcNow.AddSeconds(10);
            scan = new CancellationTokenSource();
            var pending = scan;
            int version = ++scanVersion;
            string address = server.Text.Trim();
            List<string> ids = null;
            Task.Factory.StartNew(delegate
            {
                try
                {
                    if (start)
                    {
                        local.Ensure(address, pending.Token);
                    }

                    ids = LocalModels.List(address, pending.Token);
                    return "";
                }
                catch (Exception error)
                {
                    return pending.IsCancellationRequested ? "" : LocalModels.Explain(error, "connect");
                }
            }).ContinueWith(task =>
            {
                if (IsDisposed)
                {
                    pending.Dispose();
                    return;
                }

                Ui(delegate
                {
                    pending.Dispose();
                    if (version != scanVersion)
                    {
                        return;
                    }

                    scan = null;
                    scanning = false;
                    if (working)
                    {
                        return;
                    }

                    if (ids != null)
                    {
                        serverAvailable = true;
                        installed = ids;
                        string pendingDownload = pendingModel;
                        Choices();
                        pendingModel = pendingDownload;
                        if (DateTime.UtcNow >= statusUntil)
                        {
                            DescribeChoice();
                        }
                    }
                    else if (!awaitingInstaller && DateTime.UtcNow >= statusUntil && (Choice() == null || !Choice().Installed))
                    {
                        status.Text = task.Result;
                    }

                    UpdateControls();
                });
            });
        }

        private void Download()
        {
            var item = Choice();
            if (working || item == null || item.Installed)
            {
                return;
            }

            if (!LocalModels.IsOllama(server.Text))
            {
                server.Text = LocalModels.DefaultServer;
            }

            string address = server.Text.Trim();
            List<string> ids = null;
            bool launch = false;
            string path = "";
            string selected = item.Runtime ? "" : item.Id;
            bool needsRuntime = item.Runtime || (LocalModels.IsOllama(address) && !serverAvailable && LocalOllama.FindRuntime().Length == 0);
            status.Text = "Preparing download…";
            Work("download", delegate (CancellationToken token)
            {
                if (needsRuntime && !item.Runtime)
                {
                    try
                    {
                        LocalModels.List(address, token);
                        needsRuntime = false;
                    }
                    catch
                    {
                        token.ThrowIfCancellationRequested();
                    }
                }

                if (needsRuntime)
                {
                    path = RuntimeInstaller.Download(store, delegate (string text)
                    {
                        Ui(delegate
                        {
                            status.Text = text;
                        });
                    }, token);
                    token.ThrowIfCancellationRequested();
                    RuntimeInstaller.Launch(path);
                    launch = true;
                    return selected.Length == 0 ? "Complete Ollama's installer, then choose a model." : "Complete Ollama's installer. JAF will then download the selected model.";
                }

                local.Ensure(address, token);
                LocalModels.Download(address, selected, delegate (string text)
                {
                    Ui(delegate
                    {
                        status.Text = text;
                    });
                }, token);
                ids = LocalModels.List(address, token);
                if (!ids.Contains(selected))
                {
                    throw new System.IO.IOException("Download finished, but the model is not installed yet. Press Download to retry.");
                }

                return "Model installed. Choose Test or Save.";
            }, delegate
            {
                if (launch)
                {
                    awaitingInstaller = true;
                    pendingModel = selected;
                }

                if (ids != null)
                {
                    serverAvailable = true;
                    installed = ids;
                    Choices();
                }
            });
        }

        private void Test()
        {
            if (working || Choice() == null || Choice().Runtime || !Choice().Installed)
            {
                return;
            }

            var options = Options();
            status.Text = "Loading model…";
            Work("test", delegate (CancellationToken token)
            {
                local.Ensure(options.Server, token);
                LocalModels.Warm(options.Server, options.Model, token);
                token.ThrowIfCancellationRequested();
                Ui(delegate
                {
                    status.Text = "Testing…";
                });
                return ReplyGenerator.Generate(options, new PersonalityContext(), token);
            }, delegate
            {
            });
        }

        private void SaveOptions()
        {
            if (working)
            {
                return;
            }

            var options = Options();
            if (!options.Enabled)
            {
                try
                {
                    options.Save(store);
                    Close();
                }
                catch (Exception error)
                {
                    status.Text = error.Message;
                }

                return;
            }

            if (Choice() == null || Choice().Runtime || !Choice().Installed)
            {
                DescribeChoice();
                return;
            }

            status.Text = "Saving…";
            bool saved = false;
            Work("load", delegate (CancellationToken token)
            {
                local.Ensure(options.Server, token);
                LocalModels.LocalOnly(options.Server, options.Model, token);
                token.ThrowIfCancellationRequested();
                options.Save(store);
                saved = true;
                return "Saved";
            }, delegate
            {
                if (saved)
                {
                    Close();
                }
            });
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                timer.Dispose();
                if (operation != null)
                {
                    operation.Cancel();
                }

                CancelScan();
                if (!released)
                {
                    released = true;
                    local.Release();
                }
            }

            base.Dispose(disposing);
        }
    }
}
