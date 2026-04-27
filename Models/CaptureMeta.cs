using System;

namespace RaspberryPhoto.Models;

public record CaptureMeta(
    string FileName,
    DateTime Utc,
    double? Lat,
    double? Lon,
    double? HeadingDeg
);