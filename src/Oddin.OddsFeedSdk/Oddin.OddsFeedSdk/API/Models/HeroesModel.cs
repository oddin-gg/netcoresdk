using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Xml.Serialization;

namespace Oddin.OddsFeedSdk.API.Models;

[Serializable]
[DebuggerStepThrough]
[DesignerCategory("code")]
[XmlType(AnonymousType = true)]
[XmlRoot(ElementName = "heroes", IsNullable = false)]
public class HeroesModel
{
    private hero[] _heroesField;
    private ResponseCode _responseCodeField;
    private bool _responseCodeFieldSpecified;

    /// <remarks />
    [XmlElement("hero")]
    public hero[] heroes
    {
        get => _heroesField;
        set => _heroesField = value;
    }

    /// <remarks />
    [XmlAttribute]
    public ResponseCode response_code
    {
        get => _responseCodeField;
        set => _responseCodeField = value;
    }

    /// <remarks />
    [XmlIgnore]
    public bool response_codeSpecified
    {
        get => _responseCodeFieldSpecified;
        set => _responseCodeFieldSpecified = value;
    }
}

/// <remarks />
[Serializable]
[DebuggerStepThrough]
[DesignerCategory("code")]
[XmlType]
public class hero
{
    private string _iconPathField;
    private uint _idField;
    private string _keyField;
    private string _nameField;

    /// <remarks />
    [XmlAttribute]
    public uint id
    {
        get => _idField;
        set => _idField = value;
    }

    /// <remarks />
    [XmlAttribute]
    public string name
    {
        get => _nameField;
        set => _nameField = value;
    }

    /// <remarks />
    [XmlAttribute]
    public string key
    {
        get => _keyField;
        set => _keyField = value;
    }

    /// <summary>Full URL of the hero icon; absent for a hero without an icon.</summary>
    [XmlAttribute]
    public string icon_path
    {
        get => _iconPathField;
        set => _iconPathField = value;
    }
}
