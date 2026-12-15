/* Copyright (c) Cloud Software Group, Inc. 
 * 
 * Redistribution and use in source and binary forms, 
 * with or without modification, are permitted provided 
 * that the following conditions are met: 
 * 
 * *   Redistributions of source code must retain the above 
 *     copyright notice, this list of conditions and the 
 *     following disclaimer. 
 * *   Redistributions in binary form must reproduce the above 
 *     copyright notice, this list of conditions and the 
 *     following disclaimer in the documentation and/or other 
 *     materials provided with the distribution. 
 * 
 * THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND 
 * CONTRIBUTORS "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, 
 * INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF 
 * MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE 
 * DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR 
 * CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL, 
 * SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, 
 * BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR 
 * SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS 
 * INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, 
 * WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING 
 * NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE 
 * OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF 
 * SUCH DAMAGE.
 */

using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
using XenAdmin.Core;


namespace XenAdmin.Dialogs.RestoreSession
{
    public partial class LoadSessionDialog : XenDialogBase
    {
        private static readonly log4net.ILog log = log4net.LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        private readonly Func<Task<byte[]>> _unlockWithHello;
        private readonly bool _startHelloOnShown;
        private Button _helloButton;

        /// <param name="isRetry">Whether a previous unlock attempt failed</param>
        /// <param name="unlockWithHello">Unlocks with Windows Hello, returning the main key or
        /// null if the user cancelled; null if Windows Hello unlocking is not set up. It is
        /// started automatically when the dialog first opens, unless this is a retry.</param>
        public LoadSessionDialog(bool isRetry = false, Func<Task<byte[]>> unlockWithHello = null)
        {
            InitializeComponent();
            passwordFailure1.Visible = isRetry;

            _unlockWithHello = unlockWithHello;
            _startHelloOnShown = !isRetry;

            if (_unlockWithHello != null)
                AddHelloButton();
        }

        internal override string HelpName => "LoadSessionDialog";

        public string Password => passBox.Text;

        /// <summary>
        /// The main key, if the session was unlocked with Windows Hello rather than a password.
        /// </summary>
        public byte[] MainKey { get; private set; }

        /// <summary>
        /// The button sits in the empty bottom-left cell of the layout, beside OK and Cancel.
        /// </summary>
        private void AddHelloButton()
        {
            _helloButton = new Button
            {
                AutoSize = true,
                Anchor = AnchorStyles.Bottom | AnchorStyles.Left,
                Margin = okButton.Margin,
                Text = UnlockStrings.Get("WINDOWS_HELLO_USE"),
                UseVisualStyleBackColor = true
            };
            _helloButton.Click += async (sender, e) => await UnlockWithHelloAsync();

            tableLayoutPanel1.Controls.Add(_helloButton, 0, 4);
            tableLayoutPanel1.SetColumnSpan(_helloButton, 2);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);

            if (_helloButton != null && _startHelloOnShown)
                BeginInvoke(new Action(async () => await UnlockWithHelloAsync()));
        }

        private async Task UnlockWithHelloAsync()
        {
            _helloButton.Enabled = false;
            _helloButton.Text = UnlockStrings.Get("WINDOWS_HELLO_WAITING");

            try
            {
                byte[] mainKey = await _unlockWithHello();
                if (IsDisposed)
                    return;

                if (mainKey != null)
                {
                    MainKey = mainKey;
                    DialogResult = DialogResult.OK;
                    return;
                }
            }
            catch (Exception ex)
            {
                log.Warn("Windows Hello unlock failed", ex);
                if (IsDisposed)
                    return;

                using (var dlg = new WarningDialog(string.Format(UnlockStrings.Get("WINDOWS_HELLO_UNLOCK_FAILED"), ex.Message)))
                    dlg.ShowDialog(this);
            }

            _helloButton.Text = UnlockStrings.Get("WINDOWS_HELLO_USE");
            _helloButton.Enabled = true;
            passBox.Focus();
        }

        private void passBox_TextChanged(object sender, EventArgs e)
        {
            passwordFailure1.Visible = false;
            okButton.Enabled = !string.IsNullOrEmpty(passBox.Text);
        }

        private void LoadSessionDialog_Load(object sender, EventArgs e)
        {
            if (Location.IsEmpty)
            {
                Screen s = Screen.FromControl(this);
                Location = new Point((s.Bounds.Width - Width) / 2, (s.Bounds.Height - Height) / 2);
            }
        }
    }
}