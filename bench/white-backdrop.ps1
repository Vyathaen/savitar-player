Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
$form = New-Object System.Windows.Forms.Form
$form.FormBorderStyle = "None"
$form.WindowState = "Maximized"
$form.BackColor = [System.Drawing.Color]::White
$form.TopMost = $false
# Stripes make the blur unmistakable: sharp edges turn into a soft wash.
$form.Add_Paint({
    param($s, $e)
    $brush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 220, 30, 120))
    for ($i = 0; $i -lt 60; $i++) {
        $e.Graphics.FillRectangle($brush, ($i * 90), 0, 45, $form.Height)
    }
    $brush.Dispose()
})
[System.Windows.Forms.Application]::Run($form)
