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
    /// <summary>
    /// The dialog used to set whether or not to save server usernames and passwords
    /// and whether a main password should be set to protect these passwords
    /// </summary>
    public partial class SaveAndRestoreDialog : XenDialogBase
    {
        public SaveAndRestoreDialog()
        {
            InitializeComponent();
            // do not call SaveServerlist on OK
            saveAndRestoreOptionsPage1.SaveAllAfter = false;
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            saveAndRestoreOptionsPage1.Build();

            // The page's quick unlock rows are shown or hidden at run time, so the dialog is
            // resized to fit the page rather than relying on its designed size.
            _designedClientHeight = ClientSize.Height;
            FitToPage();
            saveAndRestoreOptionsPage1.RequiredHeightChanged += (sender, args) => FitToPage();
        }

        private int _designedClientHeight;

        private void FitToPage()
        {
            int shortfall = saveAndRestoreOptionsPage1.RequiredHeight - saveAndRestoreOptionsPage1.Height;
            int height = Math.Max(_designedClientHeight, ClientSize.Height + shortfall);

            if (ClientSize.Height != height)
                ClientSize = new System.Drawing.Size(ClientSize.Width, height);
        }

        void cancelButton_Click(object sender, EventArgs e)
        {
            Close();
        }

        void okButton_Click(object sender, EventArgs e)
        {
            if (!saveAndRestoreOptionsPage1.IsValidToSave(out Control control, out string invalidReason))
            {
                saveAndRestoreOptionsPage1.ShowValidationMessages(control, invalidReason);
                DialogResult = DialogResult.None;
                return;
            }

            SaveEverything();
            Close();
        }

        private void SaveEverything()
        {
            // all prompts for old password must have been made
            saveAndRestoreOptionsPage1.Save();
            Settings.TrySaveSettings();
        }
    }
}