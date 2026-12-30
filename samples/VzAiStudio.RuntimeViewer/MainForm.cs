using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using VzAiStudio.Runtime;
using VzAiStudio.RuntimeSamples;

namespace VzAiStudio.RuntimeViewer
{
    internal sealed class MainForm : Form
    {
        private readonly TextBox _model = new TextBox { Width = 420 };
        private readonly TextBox _image = new TextBox { Width = 420 };
        private readonly ComboBox _device = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 100 };
        private readonly PictureBox _view = new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Black };
        private readonly TextBox _log = new TextBox { Dock = DockStyle.Bottom, Height = 180, Multiline = true, ScrollBars = ScrollBars.Vertical, ReadOnly = true };
        private VzModelSession _session;

        public MainForm()
        {
            Text = "VzAiStudio Runtime 檢視";
            Width = 1000;
            Height = 700;
            MinimumSize = new Size(800, 560);
            _device.Items.AddRange(new object[] { "Auto", "CUDA", "CPU" });
            _device.SelectedIndex = 0;

            var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 72, Padding = new Padding(8) };
            top.Controls.Add(new Label { Text = "模型", AutoSize = true, Padding = new Padding(0, 6, 0, 0) });
            top.Controls.Add(_model);
            var browseModel = new Button { Text = "選擇模型" };
            browseModel.Click += (_, __) => BrowseModel();
            top.Controls.Add(browseModel);
            top.Controls.Add(new Label { Text = "裝置", AutoSize = true, Padding = new Padding(8, 6, 0, 0) });
            top.Controls.Add(_device);
            var openModel = new Button { Text = "載入" };
            openModel.Click += (_, __) => LoadModel();
            top.Controls.Add(openModel);

            var mid = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 40, Padding = new Padding(8, 0, 8, 0) };
            mid.Controls.Add(new Label { Text = "影像", AutoSize = true, Padding = new Padding(0, 6, 0, 0) });
            mid.Controls.Add(_image);
            var browseImage = new Button { Text = "開圖" };
            browseImage.Click += (_, __) => BrowseImage();
            mid.Controls.Add(browseImage);
            var run = new Button { Text = "推論" };
            run.Click += (_, __) => RunOnce();
            mid.Controls.Add(run);
            var batch = new Button { Text = "批次 CSV" };
            batch.Click += (_, __) => RunBatch();
            mid.Controls.Add(batch);

            Controls.Add(_view);
            Controls.Add(_log);
            Controls.Add(mid);
            Controls.Add(top);
            FormClosed += (_, __) => DisposeSession();
        }

        private void BrowseModel()
        {
            using (var dlg = new OpenFileDialog { Filter = "VzAiStudio 模型|*.vzmodel" })
            {
                if (dlg.ShowDialog(this) == DialogResult.OK)
                    _model.Text = dlg.FileName;
            }
        }

        private void BrowseImage()
        {
            using (var dlg = new OpenFileDialog { Filter = "影像|*.bmp;*.png;*.jpg;*.jpeg" })
            {
                if (dlg.ShowDialog(this) == DialogResult.OK)
                    _image.Text = dlg.FileName;
            }
        }

        private void LoadModel()
        {
            try
            {
                DisposeSession();
                string device = Convert.ToString(_device.SelectedItem) ?? "Auto";
                _session = SampleHost.OpenSession(_model.Text, device, 0);
                var warm = _session.WarmupDetailed(4);
                var writer = new StringWriter();
                SampleHost.ApplyThresholds(_session, new SampleArgs { Model = _model.Text }, writer);
                Append("已載入。" + _session.DeviceStatusMessage);
                Append(warm.Message);
                Append(writer.ToString());
            }
            catch (Exception ex)
            {
                Append("載入失敗：" + ex.Message);
            }
        }

        private void RunOnce()
        {
            try
            {
                if (_session == null)
                    LoadModel();
                if (_session == null)
                    return;
                var image = SampleBmp.Load(_image.Text);
                var result = _session.Run(image, new VzRunOptions { KeepRawNativeJson = false });
                using (var bmp = SampleBmp.ToBitmap(image))
                {
                    SampleBmp.DrawBoxes(bmp, result);
                    var old = _view.Image;
                    _view.Image = (Bitmap)bmp.Clone();
                    if (old != null) old.Dispose();
                }

                var writer = new StringWriter();
                SampleHost.PrintResult(result, writer);
                Append(writer.ToString());
            }
            catch (Exception ex)
            {
                Append("推論失敗：" + ex.Message);
            }
        }

        private void RunBatch()
        {
            try
            {
                if (_session == null)
                    LoadModel();
                using (var dlg = new FolderBrowserDialog())
                {
                    if (dlg.ShowDialog(this) != DialogResult.OK)
                        return;
                    string csv = Path.Combine(dlg.SelectedPath, "結果.csv");
                    var writer = new StringWriter();
                    int n = SampleHost.WriteFolderCsv(_session, dlg.SelectedPath, csv, writer);
                    Append(writer.ToString());
                    Append("批次完成 " + n + " 張，已寫入 " + csv);
                }
            }
            catch (Exception ex)
            {
                Append("批次失敗：" + ex.Message);
            }
        }

        private void Append(string text)
        {
            _log.AppendText(text.TrimEnd() + Environment.NewLine);
        }

        private void DisposeSession()
        {
            if (_session == null)
                return;
            _session.Dispose();
            _session = null;
        }
    }
}
