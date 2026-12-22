namespace EntClinic.Client;

partial class MainForm
{
    private System.ComponentModel.IContainer components = null!;
    private System.Windows.Forms.TableLayoutPanel rootLayout = null!;
    private System.Windows.Forms.FlowLayoutPanel topPanel = null!;
    private System.Windows.Forms.FlowLayoutPanel rolePanel = null!;
    private System.Windows.Forms.Label lblHost = null!;
    private System.Windows.Forms.TextBox txtHost = null!;
    private System.Windows.Forms.Label lblPort = null!;
    private System.Windows.Forms.NumericUpDown numPort = null!;
    private System.Windows.Forms.Button btnPing = null!;
    private System.Windows.Forms.Button btnOpenReception = null!;
    private System.Windows.Forms.Button btnOpenRoom1 = null!;
    private System.Windows.Forms.Button btnOpenRoom2 = null!;
    private System.Windows.Forms.Button btnOpenRoom3 = null!;
    private System.Windows.Forms.Button btnOpenPharmacy = null!;
    private System.Windows.Forms.Label lblHint = null!;
    private System.Windows.Forms.TextBox txtLog = null!;

    protected override void Dispose(bool disposing)
    {
        if (disposing && (components != null))
        {
            components.Dispose();
        }
        base.Dispose(disposing);
    }

    private void InitializeComponent()
    {
        this.components = new System.ComponentModel.Container();
        this.rootLayout = new System.Windows.Forms.TableLayoutPanel();
        this.topPanel = new System.Windows.Forms.FlowLayoutPanel();
        this.rolePanel = new System.Windows.Forms.FlowLayoutPanel();
        this.lblHost = new System.Windows.Forms.Label();
        this.txtHost = new System.Windows.Forms.TextBox();
        this.lblPort = new System.Windows.Forms.Label();
        this.numPort = new System.Windows.Forms.NumericUpDown();
        this.btnPing = new System.Windows.Forms.Button();
        this.btnOpenReception = new System.Windows.Forms.Button();
        this.btnOpenRoom1 = new System.Windows.Forms.Button();
        this.btnOpenRoom2 = new System.Windows.Forms.Button();
        this.btnOpenRoom3 = new System.Windows.Forms.Button();
        this.btnOpenPharmacy = new System.Windows.Forms.Button();
        this.lblHint = new System.Windows.Forms.Label();
        this.txtLog = new System.Windows.Forms.TextBox();
        this.rootLayout.SuspendLayout();
        this.topPanel.SuspendLayout();
        this.rolePanel.SuspendLayout();
        ((System.ComponentModel.ISupportInitialize)(this.numPort)).BeginInit();
        this.SuspendLayout();
        //
        // rootLayout
        //
        this.rootLayout.ColumnCount = 1;
        this.rootLayout.ColumnStyles.Add(new System.Windows.Forms.ColumnStyle(System.Windows.Forms.SizeType.Percent, 100F));
        this.rootLayout.Controls.Add(this.topPanel, 0, 0);
        this.rootLayout.Controls.Add(this.rolePanel, 0, 1);
        this.rootLayout.Controls.Add(this.lblHint, 0, 2);
        this.rootLayout.Controls.Add(this.txtLog, 0, 3);
        this.rootLayout.Dock = System.Windows.Forms.DockStyle.Fill;
        this.rootLayout.Name = "rootLayout";
        this.rootLayout.Padding = new System.Windows.Forms.Padding(12);
        this.rootLayout.RowCount = 4;
        this.rootLayout.RowStyles.Add(new System.Windows.Forms.RowStyle(System.Windows.Forms.SizeType.AutoSize));
        this.rootLayout.RowStyles.Add(new System.Windows.Forms.RowStyle(System.Windows.Forms.SizeType.AutoSize));
        this.rootLayout.RowStyles.Add(new System.Windows.Forms.RowStyle(System.Windows.Forms.SizeType.AutoSize));
        this.rootLayout.RowStyles.Add(new System.Windows.Forms.RowStyle(System.Windows.Forms.SizeType.Percent, 100F));
        this.rootLayout.Size = new System.Drawing.Size(820, 460);
        //
        // topPanel
        //
        this.topPanel.AutoSize = true;
        this.topPanel.Controls.Add(this.lblHost);
        this.topPanel.Controls.Add(this.txtHost);
        this.topPanel.Controls.Add(this.lblPort);
        this.topPanel.Controls.Add(this.numPort);
        this.topPanel.Controls.Add(this.btnPing);
        this.topPanel.Dock = System.Windows.Forms.DockStyle.Fill;
        //
        // lblHost / txtHost / lblPort / numPort / btnPing
        //
        this.lblHost.AutoSize = true;
        this.lblHost.Margin = new System.Windows.Forms.Padding(3, 8, 3, 0);
        this.lblHost.Text = "Server IP (LAN):";

        this.txtHost.Size = new System.Drawing.Size(170, 23);
        this.txtHost.Text = "127.0.0.1";

        this.lblPort.AutoSize = true;
        this.lblPort.Margin = new System.Windows.Forms.Padding(10, 8, 3, 0);
        this.lblPort.Text = "Port:";

        this.numPort.Maximum = new decimal(new int[] { 65535, 0, 0, 0 });
        this.numPort.Minimum = new decimal(new int[] { 1, 0, 0, 0 });
        this.numPort.Size = new System.Drawing.Size(80, 23);
        this.numPort.Value = new decimal(new int[] { 5000, 0, 0, 0 });

        this.btnPing.AutoSize = true;
        this.btnPing.Margin = new System.Windows.Forms.Padding(8, 2, 3, 2);
        this.btnPing.Text = "Kiểm tra PING";
        this.btnPing.UseVisualStyleBackColor = true;
        this.btnPing.Click += new System.EventHandler(this.btnPing_Click);
        //
        // rolePanel
        //
        this.rolePanel.AutoSize = true;
        this.rolePanel.Dock = System.Windows.Forms.DockStyle.Fill;
        this.rolePanel.Margin = new System.Windows.Forms.Padding(3, 8, 3, 6);
        this.rolePanel.Controls.Add(this.btnOpenReception);
        this.rolePanel.Controls.Add(this.btnOpenRoom1);
        this.rolePanel.Controls.Add(this.btnOpenRoom2);
        this.rolePanel.Controls.Add(this.btnOpenRoom3);
        this.rolePanel.Controls.Add(this.btnOpenPharmacy);

        this.btnOpenReception.Size = new System.Drawing.Size(185, 42);
        this.btnOpenReception.Text = "Quầy nhận bệnh (F4)";
        this.btnOpenReception.UseVisualStyleBackColor = true;
        this.btnOpenReception.Click += new System.EventHandler(this.btnOpenReception_Click);

        this.btnOpenRoom1.Size = new System.Drawing.Size(195, 42);
        this.btnOpenRoom1.Text = "Phòng 1 — Bác sĩ (F4)";
        this.btnOpenRoom1.UseVisualStyleBackColor = true;
        this.btnOpenRoom1.Click += new System.EventHandler(this.btnOpenRoom1_Click);

        this.btnOpenRoom2.Size = new System.Drawing.Size(185, 42);
        this.btnOpenRoom2.Text = "Phòng 2 — Thính lực (F5)";
        this.btnOpenRoom2.UseVisualStyleBackColor = true;
        this.btnOpenRoom2.Click += new System.EventHandler(this.btnOpenRoom2_Click);

        this.btnOpenRoom3.Size = new System.Drawing.Size(180, 42);
        this.btnOpenRoom3.Text = "Phòng 3 — Nội soi (F5)";
        this.btnOpenRoom3.UseVisualStyleBackColor = true;
        this.btnOpenRoom3.Click += new System.EventHandler(this.btnOpenRoom3_Click);

        this.btnOpenPharmacy.Size = new System.Drawing.Size(185, 42);
        this.btnOpenPharmacy.Text = "Phòng 4 — Quầy thuốc (F5)";
        this.btnOpenPharmacy.UseVisualStyleBackColor = true;
        this.btnOpenPharmacy.Click += new System.EventHandler(this.btnOpenPharmacy_Click);
        //
        // lblHint
        //
        this.lblHint.AutoSize = true;
        this.lblHint.Margin = new System.Windows.Forms.Padding(3, 2, 3, 6);
        this.lblHint.Text = "Gợi ý demo D5: có thể bấm \"Quầy nhận bệnh (F4)\" nhiều lần để mở 2 quầy song song.";
        //
        // txtLog
        //
        this.txtLog.Dock = System.Windows.Forms.DockStyle.Fill;
        this.txtLog.Multiline = true;
        this.txtLog.ReadOnly = true;
        this.txtLog.ScrollBars = System.Windows.Forms.ScrollBars.Vertical;
        //
        // MainForm
        //
        this.AutoScaleDimensions = new System.Drawing.SizeF(7F, 15F);
        this.AutoScaleMode = System.Windows.Forms.AutoScaleMode.Font;
        this.ClientSize = new System.Drawing.Size(820, 460);
        this.Controls.Add(this.rootLayout);
        this.MinimumSize = new System.Drawing.Size(660, 380);
        this.Name = "MainForm";
        this.Text = "ENT Clinic Launcher — Nhóm 6 (F4 & F5)";
        this.rootLayout.ResumeLayout(false);
        this.rootLayout.PerformLayout();
        this.topPanel.ResumeLayout(false);
        this.topPanel.PerformLayout();
        this.rolePanel.ResumeLayout(false);
        ((System.ComponentModel.ISupportInitialize)(this.numPort)).EndInit();
        this.ResumeLayout(false);
    }
}
