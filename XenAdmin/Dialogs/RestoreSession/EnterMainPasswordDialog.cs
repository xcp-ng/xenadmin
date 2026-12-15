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
using System.Windows.Forms;


namespace XenAdmin.Dialogs.RestoreSession
{
    public partial class EnterMainPasswordDialog : XenDialogBase
    {
        private readonly Func<string, bool> _verifyPassword;

        /// <param name="verifyPassword">Returns whether the entered password is the main password</param>
        public EnterMainPasswordDialog(Func<string, bool> verifyPassword)
        {
            InitializeComponent();
            _verifyPassword = verifyPassword;
            passwordError.Visible = false;
        }

        /// <summary>
        /// The verified main password, once the dialog has returned OK.
        /// </summary>
        public string Password => mainTextBox.Text;

        private void okButton_Click(object sender, EventArgs e)
        {
            bool correct;
            Cursor.Current = Cursors.WaitCursor;
            try
            {
                correct = !string.IsNullOrEmpty(mainTextBox.Text) && _verifyPassword(mainTextBox.Text);
            }
            finally
            {
                Cursor.Current = Cursors.Default;
            }

            if (correct)
            {
                DialogResult = DialogResult.OK;
            }
            else
            {
                passwordError.Visible = true;
                mainTextBox.Focus();
                mainTextBox.SelectAll();
            }
        }

        private void mainTextBox_TextChanged(object sender, EventArgs e)
        {
            passwordError.Visible = false;
            okButton.Enabled = !string.IsNullOrEmpty(mainTextBox.Text);
        }
    }
}