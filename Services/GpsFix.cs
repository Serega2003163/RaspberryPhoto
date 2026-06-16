using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace RaspberryPhoto.Services
{
    public record GpsFix(double Lat, double Lon, DateTime Utc, double? SpeedKmh = null);
    
}
