using NavigationRegression;

var (passed, failed) = await CloudHoldTests.RunAsync();
Console.WriteLine($"FlightInput: {passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
