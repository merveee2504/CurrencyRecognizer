using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace App.WinForms
{
    partial class Form1
    {
        private System.ComponentModel.IContainer components = null;

        private MenuStrip menu;
        private StatusStrip status;
        private ToolStripStatusLabel statusLbl;

        private TableLayoutPanel root;
        private TableLayoutPanel main;

        private PictureBox pic;
        private Label lblDrop;

        private Button btnOpen;
        private Button btnClear;
        private Label lblMetrics;
        private Label lblPred;
        private Label lblTop5Title;
        private Panel top5Host;

        private CheckBox chkDetails;
        private DataGridView gridBatch;

        protected override void Dispose(bool disposing)
        {
            if (disposing && components is not null)
                components.Dispose();
            base.Dispose(disposing);
        }

        private void InitializeComponent()
        {
            components = new System.ComponentModel.Container();

            SuspendLayout();
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Segoe UI", 10F, FontStyle.Regular, GraphicsUnit.Point);
            Text = "Currency Recognition (BGN / EUR)";
            MinimumSize = new Size(1080, 720);
            ClientSize = new Size(1180, 760);
            StartPosition = FormStartPosition.CenterScreen;
            DoubleBuffered = true;

            // menu
            menu = new MenuStrip();
            var mFile = new ToolStripMenuItem("&File");
            var mOpen = new ToolStripMenuItem("&Open image…", null, btnOpen_Click) { ShortcutKeys = Keys.Control | Keys.O };
            var mOpenDemo = new ToolStripMenuItem("Open &demo folder…", null, BtnOpenDemoFolder_Click);
            var mOpenBatch = new ToolStripMenuItem("Open &batch folder…", null, BtnOpenBatchFolder_Click) { ShortcutKeys = Keys.Control | Keys.B };
            var mOpenResults = new ToolStripMenuItem("Open &results folder…", null, (s, e) =>
            {
                try
                {
                    var root = GetSolutionRoot();
                    var res = Path.Combine(root, "results");
                    if (!Directory.Exists(res)) Directory.CreateDirectory(res);
                    Process.Start("explorer.exe", res);
                }
                catch { }
            })
            { ShortcutKeys = Keys.Control | Keys.R };
            var mExportCsv = new ToolStripMenuItem("&Export last batch CSV…", null, BtnExportCsv_Click);
            var mClear = new ToolStripMenuItem("&Clear image/result", null, (s, e) => BtnClear_Click(s, e));
            mClear.ShortcutKeyDisplayString = "Esc";
            var mExit = new ToolStripMenuItem("E&xit", null, (s, e) => Close());

            mFile.DropDownItems.AddRange(new ToolStripItem[] {
                mOpen, mOpenDemo, mOpenBatch, mOpenResults, mExportCsv,
                new ToolStripSeparator(), mClear, new ToolStripSeparator(), mExit
            });

            var mHelp = new ToolStripMenuItem("&Help", null, (s, e) =>
            {
                var modelInfo = File.Exists(_modelPath)
                    ? $"Model: {new FileInfo(_modelPath).Length / 1024 / 1024.0:0.0} MB, updated {File.GetLastWriteTime(_modelPath):yyyy-MM-dd}"
                    : "Model: not found";
                MessageBox.Show(
                    "BGN/EUR Banknote Recognition (WinForms + ML.NET)\n" +
                    "- Single image and batch recognition\n" +
                    "- Top-5 probabilities and Micro/Macro accuracy (batch)\n" +
                    "- CSV export of results\n\n" +
                    modelInfo,
                    "About", MessageBoxButtons.OK, MessageBoxIcon.Information);
            });

            menu.Items.AddRange(new ToolStripItem[] { mFile, mHelp });
            MainMenuStrip = menu;

            // status bar
            status = new StatusStrip();
            statusLbl = new ToolStripStatusLabel("Ready");
            status.Items.Add(statusLbl);

            // root
            root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                Padding = new Padding(10)
            };
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            // main split
            main = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1
            };
            main.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 62));
            main.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 38));

            // left (image)
            var leftHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(10) };
            pic = new PictureBox
            {
                Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.FixedSingle,
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Color.White
            };
            lblDrop = new Label
            {
                Text = "Use File → Open image…",
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = Color.FromArgb(140, 145, 152),
                Font = new Font("Segoe UI", 18F, FontStyle.Italic),
                BackColor = Color.Transparent
            };
            var imgArea = new Panel { Dock = DockStyle.Fill };
            imgArea.Controls.Add(lblDrop);
            imgArea.Controls.Add(pic);
            leftHost.Controls.Add(imgArea);

            // right (controls)
            var right = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 9,
                Padding = new Padding(10, 4, 10, 10)
            };
            for (int i = 0; i < 8; i++) right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            right.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            btnOpen = new Button
            {
                Text = "Open image and recognize",
                Dock = DockStyle.Top,
                Height = 52,
                Margin = new Padding(0, 0, 0, 8),
                TextAlign = ContentAlignment.MiddleCenter,
                AutoSize = false
            };
            btnOpen.Click += btnOpen_Click;

            btnClear = new Button
            {
                Text = "Clear image / result",
                Dock = DockStyle.Top,
                Height = 40,
                Margin = new Padding(0, 6, 0, 8),
                TextAlign = ContentAlignment.MiddleCenter,
                AutoSize = false
            };
            btnClear.Click += BtnClear_Click;

            lblMetrics = new Label
            {
                Text = "Classes: n/a   •   Micro n/a   •   Macro n/a",
                AutoSize = true,
                ForeColor = Color.FromArgb(120, 125, 135),
                Font = new Font("Segoe UI", 9.5f, FontStyle.Regular),
                Margin = new Padding(2, 0, 2, 6)
            };

            lblPred = new Label
            {
                Text = "",
                AutoSize = true,
                Font = new Font("Segoe UI", 20F, FontStyle.Bold),
                Margin = new Padding(0, 6, 0, 10)
            };

            lblTop5Title = new Label
            {
                Text = "Top-5 probabilities",
                AutoSize = true,
                Font = new Font("Segoe UI", 11.5f, FontStyle.Bold),
                Margin = new Padding(0, 0, 0, 6)
            };

            top5Host = new Panel
            {
                Dock = DockStyle.Top,
                Height = 160,
                Margin = new Padding(0, 0, 0, 10)
            };

            chkDetails = new CheckBox
            {
                Text = "Show per-file details",
                AutoSize = true,
                Margin = new Padding(0, 8, 0, 4)
            };
            chkDetails.CheckedChanged += (s, e) => { gridBatch.Visible = chkDetails.Checked; };

            gridBatch = new DataGridView
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                BorderStyle = BorderStyle.FixedSingle,
                Visible = false
            };
            gridBatch.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "File", FillWeight = 54 });
            gridBatch.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Prediction", FillWeight = 26 });
            gridBatch.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Confidence", FillWeight = 20 });

            // assemble right
            right.Controls.Add(btnOpen, 0, 0);
            right.Controls.Add(btnClear, 0, 1);
            right.Controls.Add(lblMetrics, 0, 2);
            right.Controls.Add(lblPred, 0, 3);
            right.Controls.Add(lblTop5Title, 0, 4);
            right.Controls.Add(top5Host, 0, 5);
            right.Controls.Add(chkDetails, 0, 6);
            right.Controls.Add(gridBatch, 0, 7);

            // footer
            var lblFooter = new Label
            {
                Text = "Developed by Merve Ali · CST · TU–Sofia, Plovdiv Branch · 2025",
                AutoSize = true,
                ForeColor = Color.FromArgb(120, 120, 120),
                Margin = new Padding(0, 6, 0, 0)
            };

            // Никакви ToolTip-и за Drag&Drop/Ctrl+V!
            // (махнато е: tips.SetToolTip(pic, "..."))

            // assemble
            main.Controls.Add(leftHost, 0, 0);
            main.Controls.Add(right, 1, 0);

            root.Controls.Add(main, 0, 0);
            root.Controls.Add(lblFooter, 0, 1);

            Controls.Add(root);
            Controls.Add(status);
            Controls.Add(menu);

            ResumeLayout(false);
            PerformLayout();
        }
    }
}

