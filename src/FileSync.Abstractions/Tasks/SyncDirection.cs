namespace FileSync.Abstractions.Tasks;

/// <summary>同步方向。A/B 对等，默认 TwoWay。</summary>
public enum SyncDirection
{
    TwoWay = 0,
    OneWayToB,
    OneWayToA,
}
