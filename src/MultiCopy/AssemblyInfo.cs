using System.Runtime.CompilerServices;
using System.Windows;

[assembly:ThemeInfo(
    ResourceDictionaryLocation.None,            //where theme specific resource dictionaries are located
                                                //(used if a resource is not found in the page,
                                                // or application resource dictionaries)
    ResourceDictionaryLocation.SourceAssembly   //where the generic resource dictionary is located
                                                //(used if a resource is not found in the page,
                                                // app, or any theme specific resource dictionaries)
)]

// 逻辑层测试（tests/MultiCopy.Tests）直接构造 internal 类型（PasteExecutor、ImageEncodeCache 等），
// 并把 internal 成员当作被测对象
[assembly:InternalsVisibleTo("MultiCopy.Tests")]
