"""Verify ownership and byte boundaries for intensity chart reads."""

import subprocess
import unittest

from dotnet_probe import build_probe


class RatingChartTests(unittest.TestCase):
    def test_rating_chart_lifetime(self):
        probe = build_probe(type(self), "Runtime/RatingChart.cs", "Tests/RatingChartProbe.cs")
        subprocess.run(["dotnet", probe], check=True)
