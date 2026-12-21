using EitHost.Core.Hardware.Pnp;

namespace EitHost.Core.Pairing;

public sealed class ManualPairingSession
{
    private readonly List<EitSetPairing> pairings = [];

    public IReadOnlyList<EitSetPairing> Pairings => pairings;

    public string SuggestNextLabel()
    {
        var next = pairings.Count + 1;
        while (pairings.Any(pairing => string.Equals(pairing.Label, $"EIT-{next:00}", StringComparison.OrdinalIgnoreCase)))
            next++;
        return $"EIT-{next:00}";
    }

    public int SuggestNextDeviceNumber()
    {
        var next = 0;
        while (pairings.Any(pairing => pairing.Usb2070DeviceNumber == next)) next++;
        return next;
    }

    public EitSetPairing Bind(
        string label,
        int usb2070DeviceNumber,
        PnpDeviceCandidate usb2070Candidate,
        PnpDeviceCandidate ddsSerialCandidate)
    {
        var pairing = new EitSetPairing(
            label,
            usb2070DeviceNumber,
            usb2070Candidate,
            ddsSerialCandidate,
            DateTimeOffset.UtcNow);

        if (pairings.Any(existing => string.Equals(existing.Label, pairing.Label, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"Device label '{pairing.Label}' already exists in this pairing session.");
        }

        if (pairings.Any(existing => SameCandidate(existing.Usb2070Candidate, pairing.Usb2070Candidate)))
        {
            throw new InvalidOperationException("The selected USB2070 candidate is already paired.");
        }

        if (pairings.Any(existing => existing.Usb2070DeviceNumber == pairing.Usb2070DeviceNumber))
        {
            throw new InvalidOperationException($"USB2070 device #{pairing.Usb2070DeviceNumber} is already paired.");
        }

        if (pairings.Any(existing => SameSerialPort(existing.DdsSerialCandidate, pairing.DdsSerialCandidate)))
        {
            throw new InvalidOperationException("The selected DDS serial candidate is already paired.");
        }

        pairings.Add(pairing);
        return pairing;
    }

    public void Clear()
    {
        pairings.Clear();
    }

    public void ReplaceAll(IEnumerable<EitSetPairing> replacementPairings)
    {
        ArgumentNullException.ThrowIfNull(replacementPairings);
        var replacements = replacementPairings.ToArray();
        for (var index = 0; index < replacements.Length; index++)
        {
            var pairing = replacements[index];
            if (replacements.Take(index).Any(existing => string.Equals(existing.Label, pairing.Label, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"Device label '{pairing.Label}' already exists in this pairing session.");
            }

            if (replacements.Take(index).Any(existing => SameCandidate(existing.Usb2070Candidate, pairing.Usb2070Candidate)))
            {
                throw new InvalidOperationException("The selected USB2070 candidate is already paired.");
            }

            if (replacements.Take(index).Any(existing => existing.Usb2070DeviceNumber == pairing.Usb2070DeviceNumber))
            {
                throw new InvalidOperationException($"USB2070 device #{pairing.Usb2070DeviceNumber} is already paired.");
            }

            if (replacements.Take(index).Any(existing => SameSerialPort(existing.DdsSerialCandidate, pairing.DdsSerialCandidate)))
            {
                throw new InvalidOperationException("The selected DDS serial candidate is already paired.");
            }
        }

        pairings.Clear();
        pairings.AddRange(replacements);
    }

    private static bool SameSerialPort(PnpDeviceCandidate left, PnpDeviceCandidate right) =>
        SameCandidate(left, right) || (!string.IsNullOrWhiteSpace(left.PortName) &&
            string.Equals(left.PortName.Trim(), right.PortName?.Trim(), StringComparison.OrdinalIgnoreCase));

    private static bool SameCandidate(PnpDeviceCandidate left, PnpDeviceCandidate right)
    {
        return string.Equals(left.IdentityKey, right.IdentityKey, StringComparison.OrdinalIgnoreCase);
    }
}
