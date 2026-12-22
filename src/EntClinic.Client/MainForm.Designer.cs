namespace EntClinic.Client;

partial class MainForm
{
    private System.ComponentModel.IContainer components = null!;
    private System.Windows.Forms.TableLayoutPanel rootLayout = null!;
    private System.Windows.Forms.FlowLayoutPanel topPanel = null!;
    private System.Windows.Forms.Label lblHost = null!;
    private System.Windows.Forms.TextBox txtHost = null!;
    private System.Windows.Forms.Label lblPort = null!;
    private System.Windows.Forms.NumericUpDown numPort = null!;
    private System.Windows.Forms.Button btnConnect = null!;
    private System.Windows.Forms.Button btnPing = null!;
    private System.Windows.Forms.Button btnUpload = null!;
    private System.Windows.Forms.Label lblStatus = null!;
    private System.Windows.Forms.ProgressBar progressUpload = null!;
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
        this.lblHost = new System.Windows.Forms.Label();
        this.txtHost = new System.Windows.Forms.TextBox();
        this.lblPort = new System.Windows.Forms.Label();
        this.numPort = new System.Windows.Forms.NumericUpDown();
        this.btnConnect = new System.Windows.Forms.Button();
        this.btnPing = new System.Windows.Forms.Button();
        this.btnUpload = new System.Windows.Forms.Button();
        this.lblStatus = new System.Windows.Forms.Label();
        this.progressUpload = new System.Windows.Forms.ProgressBar();
        this.txtLog = new System.Windows.Forms.TextBox();
        this.rootLayout.SuspendLayout();
        this.topPanel.SuspendLayout();
        ((System.ComponentModel.ISupportInitialize)(this.numPort)).BeginInit();
        this.SuspendLayout();
        //
        // rootLayout
        //
        this.rootLayout.ColumnCount = 1;
        this.rootLayout.ColumnStyles.Add(new System.Windows.Forms.ColumnStyle(System.Windows.Forms.SizeType.Percent, 100F));
        this.rootLayout.Controls.Add(this.topPanel, 0, 0);
        this.rootLayout.Controls.Add(this.lblStatus, 0, 1);
        this.rootLayout.Controls.Add(this.progressUpload, 0, 2);
        this.rootLayout.Controls.Add(this.txtLog, 0, 3);
        this.rootLayout.Dock = System.Windows.Forms.DockStyle.Fill;
        this.rootLayout.Location = new System.Drawing.Point(0, 0);
        this.rootLayout.Name = "rootLayout";
        this.rootLayout.Padding = new System.Windows.Forms.Padding(10);
        this.rootLayout.RowCount = 4;
        this.rootLayout.RowStyles.Add(new System.Windows.Forms.RowStyle(System.Windows.Forms.SizeType.AutoSize));
        this.rootLayout.RowStyles.Add(new System.Windows.Forms.RowStyle(System.Windows.Forms.SizeType.AutoSize));
        this.rootLayout.RowStyles.Add(new System.Windows.Forms.RowStyle(System.Windows.Forms.SizeType.Absolute, 26F));
        this.rootLayout.RowStyles.Add(new System.Windows.Forms.RowStyle(System.Windows.Forms.SizeType.Percent, 100F));
        this.rootLayout.Size = new System.Drawing.Size(820, 500);
        this.rootLayout.TabIndex = 0;
        //
        // topPanel
        //
        this.topPanel.AutoSize = true;
        this.topPanel.Controls.Add(this.lblHost);
        this.topPanel.Controls.Add(this.txtHost);
        this.topPanel.Controls.Add(this.lblPort);
        this.topPanel.Controls.Add(this.numPort);
        this.topPanel.Controls.Add(this.btnConnect);
        this.topPanel.Controls.Add(this.btnPing);
        this.topPanel.Controls.Add(this.btnUpload);
        this.topPanel.Dock = System.Windows.Forms.DockStyle.Fill;
        this.topPanel.Location = new System.Drawing.Point(13, 13);
        this.topPanel.Name = "topPanel";
        this.topPanel.Size = new System.Drawing.Size(794, 34);
        this.topPanel.TabIndex = 0;
        //
        // lblHost
        //
        this.lblHost.AutoSize = true;
        this.lblHost.Margin = new System.Windows.Forms.Padding(3, 8, 3, 0);
        this.lblHost.Name = "lblHost";
        this.lblHost.TabIndex = 0;
        this.lblHost.Text = "Server IP:";
        //
        // txtHost
        //
        this.txtHost.Name = "txtHost";
        this.txtHost.Size = new System.Drawing.Size(150, 23);
        this.txtHost.TabIndex = 1;
        this.txtHost.Text = "127.0.0.1";
        //
        // lblPort
        //
        this.lblPort.AutoSize = true;
        this.lblPort.Margin = new System.Windows.Forms.Padding(8, 8, 3, 0);
        this.lblPort.Name = "lblPort";
        this.lblPort.TabIndex = 2;
        this.lblPort.Text = "Port:";
        //
        // numPort
        //
        this.numPort.Maximum = new decimal(new int[] { 65535, 0, 0, 0 });
        this.numPort.Minimum = new decimal(new int[] { 1, 0, 0, 0 });
        this.numPort.Name = "numPort";
        this.numPort.Size = new System.Drawing.Size(80, 23);
        this.numPort.TabIndex = 3;
        this.numPort.Value = new decimal(new int[] { 5000, 0, 0, 0 });
        //
        // btnConnect
        //
        this.btnConnect.AutoSize = true;
        this.btnConnect.Name = "btnConnect";
        this.btnConnect.TabIndex = 4;
        this.btnConnect.Text = "Kết nối";
        this.btnConnect.UseVisualStyleBackColor = true;
        this.btnConnect.Click += new System.EventHandler(this.btnConnect_Click);
        //
        // btnPing
        //
        this.btnPing.AutoSize = true;
        this.btnPing.Enabled = false;
        this.btnPing.Name = "btnPing";
        this.btnPing.TabIndex = 5;
        this.btnPing.Text = "Gửi PING";
        this.btnPing.UseVisualStyleBackColor = true;
        this.btnPing.Click += new System.EventHandler(this.btnPing_Click);
        //
        // btnUpload
        //
        this.btnUpload.AutoSize = true;
        this.btnUpload.Enabled = false;
        this.btnUpload.Name = "btnUpload";
        this.btnUpload.TabIndex = 6;
        this.btnUpload.Text = "Tải file chunk";
        this.btnUpload.UseVisualStyleBackColor = true;
        this.btnUpload.Click += new System.EventHandler(this.btnUpload_Click);
        //
        // lblStatus
        //
        this.lblStatus.AutoSize = true;
        this.lblStatus.Margin = new System.Windows.Forms.Padding(3, 6, 3, 4);
        this.lblStatus.Name = "lblStatus";
        this.lblStatus.TabIndex = 1;
        this.lblStatus.Text = "Trạng thái: Chưa kết nối";
        //
        // progressUpload
        //
        this.progressUpload.Dock = System.Windows.Forms.DockStyle.Fill;
        this.progressUpload.Name = "progressUpload";
        this.progressUpload.TabIndex = 2;
        //
        // txtLog
        //
        this.txtLog.Dock = System.Windows.Forms.DockStyle.Fill;
        this.txtLog.Multiline = true;
        this.txtLog.Name = "txtLog";
        this.txtLog.ReadOnly = true;
        this.txtLog.ScrollBars = System.Windows.Forms.ScrollBars.Vertical;
        this.txtLog.TabIndex = 3;
        //
        // MainForm
        //
        this.AutoScaleDimensions = new System.Drawing.SizeF(7F, 15F);
        this.AutoScaleMode = System.Windows.Forms.AutoScaleMode.Font;
        this.ClientSize = new System.Drawing.Size(820, 500);
        this.Controls.Add(this.rootLayout);
        this.MinimumSize = new System.Drawing.Size(640, 360);
        this.Name = "MainForm";
        this.Text = "ENT Clinic Client (F1 NetClient Shell)";
        this.FormClosing += new System.Windows.Forms.FormClosingEventHandler(this.MainForm_FormClosing);
        this.rootLayout.ResumeLayout(false);
        this.rootLayout.PerformLayout();
        this.topPanel.ResumeLayout(false);
        this.topPanel.PerformLayout();
        ((System.ComponentModel.ISupportInitialize)(this.numPort)).EndInit();
        this.ResumeLayout(false);
    }
}
