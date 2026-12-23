// Test 146: TaxiController removed. It was dead code -- nothing
// referenced it; all real taxi logic lives in AircraftManager
// (UpdateTaxiOut/UpdateTaxiIn/AdvancePastReachedWaypoints).
// The file is emptied rather than deleted because the GitHub
// push tool cannot delete files; a future ground controller
// (ATC phase) can reclaim this file.
