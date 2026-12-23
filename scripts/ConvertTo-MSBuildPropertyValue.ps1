[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [AllowEmptyString()]
    [string]$Value
)

$Value.
    Replace('%', '%25').
    Replace(',', '%2C').
    Replace(';', '%3B')
