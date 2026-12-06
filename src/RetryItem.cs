namespace L1nyux {
internal sealed class PendingRequest {
    public string ProjectId {get;set;}
    public string PresetId {get;set;}
    public string Endpoint {get;set;}
    public string Protocol {get;set;}
    public string ModelPath {get;set;}
    public string[] Exclusions {get;set;}
    public bool ToolEffectsPossible {get;set;}
}

internal sealed class RetryItem {
    public Turn Input {get;set;}
    public PendingRequest Request {get;set;}
    public string Error {get;set;}
    public bool ChangedFiles {get;set;}
}
}
