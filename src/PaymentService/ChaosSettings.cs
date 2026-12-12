namespace PaymentService;

/// <summary>How badly the service should behave. ErrorRate goes from 0.0 (never fails) to 1.0 (always fails).</summary>
public record ChaosSettings(int LatencyMs, double ErrorRate);

/// <summary>Holds the current settings, so they can be swapped live through POST /admin/chaos.</summary>
public class ChaosState
{
    private volatile ChaosSettings _current = new(LatencyMs: 0, ErrorRate: 0);

    public ChaosSettings Current
    {
        get => _current;
        set => _current = value;
    }
}
