using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace YMMProjectManager.Infrastructure.Relink;

//CSJ,enum=RelinkStatus,再リンク状態
public enum RelinkStatus
{
    //CSJ,field=Existing,既存
    Existing,
    //CSJ,field=Missing,欠落
    Missing,
    //CSJ,field=Updated,更新済み
    Updated,
    Ambiguous,
    //CSJ,field=NotFound,未検出
    NotFound,
    //CSJ,field=Failed,失敗
    Failed,
}

//CSJ,class=RelinkRow,再リンク行
public sealed class RelinkRow : INotifyPropertyChanged
{
    //CSJ,field=status,状態
    private RelinkStatus status;
    //CSJ,field=candidateCount,候補件数
    private int candidateCount;
    //CSJ,field=selectedCandidate,選択中の候補
    private string? selectedCandidate;
    //CSJ,field=message,メッセージ
    private string message = string.Empty;

    //CSJ,property=RowIndex,行インデックス
    public int RowIndex { get; init; }
    //CSJ,property=TypeHint,型の手掛かり
    public string TypeHint { get; init; } = string.Empty;
    //CSJ,property=OriginalPath,元のパス
    public string OriginalPath { get; init; } = string.Empty;
    //CSJ,property=FileName,ファイル名
    public string FileName { get; init; } = string.Empty;
    //CSJ,property=Extension,拡張子
    public string Extension { get; init; } = string.Empty;
    internal bool CanRewrite { get; init; } = true;
    //CSJ,property=Candidates,候補一覧
    public ObservableCollection<string> Candidates { get; } = [];

    //CSJ,property=Status,状態
    public RelinkStatus Status
    {
        get => status;
        set
        {
            if (SetProperty(ref status, value))
            {
                OnPropertyChanged(nameof(IsEditable));
            }
        }
    }

    //CSJ,property=CandidateCount,候補件数
    public int CandidateCount
    {
        get => candidateCount;
        set => SetProperty(ref candidateCount, value);
    }

    //CSJ,property=SelectedCandidate,選択中の候補
    public string? SelectedCandidate
    {
        get => selectedCandidate;
        set
        {
            if (SetProperty(ref selectedCandidate, value) && Status == RelinkStatus.Ambiguous && !string.IsNullOrWhiteSpace(value))
                Status = RelinkStatus.Updated;
        }
    }

    //CSJ,property=Message,メッセージ
    public string Message
    {
        get => message;
        set => SetProperty(ref message, value);
    }

    //CSJ,property=IsEditable,編集可能か
    public bool IsEditable => Status == RelinkStatus.Ambiguous || (Status == RelinkStatus.Updated && CandidateCount > 1);

    //CSJ,event=PropertyChanged,プロパティ変更済み
    public event PropertyChangedEventHandler? PropertyChanged;

    //CSJ,method=SetProperty,プロパティを設定する
    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(name);
        return true;
    }

    //CSJ,method=OnPropertyChanged,プロパティ変更済み時の処理
    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

//CSJ,class=RelinkSearchInputRow,再リンク検索入力行
public sealed class RelinkSearchInputRow
{
    //CSJ,property=RowIndex,行インデックス
    public int RowIndex { get; init; }
    //CSJ,property=TypeHint,型の手掛かり
    public string TypeHint { get; init; } = string.Empty;
    //CSJ,property=OriginalPath,元のパス
    public string OriginalPath { get; init; } = string.Empty;
    //CSJ,property=FileName,ファイル名
    public string FileName { get; init; } = string.Empty;
    //CSJ,property=Extension,拡張子
    public string Extension { get; init; } = string.Empty;
    //CSJ,property=CurrentStatus,現在の状態
    public RelinkStatus CurrentStatus { get; init; }
}

//CSJ,class=RelinkRowUpdate,再リンク行更新
public sealed class RelinkRowUpdate
{
    //CSJ,property=RowIndex,行インデックス
    public int RowIndex { get; init; }
    //CSJ,property=Status,状態
    public RelinkStatus Status { get; init; }
    //CSJ,property=SelectedCandidate,選択中の候補
    public string? SelectedCandidate { get; init; }
    //CSJ,property=Candidates,候補一覧
    public IReadOnlyList<string> Candidates { get; init; } = Array.Empty<string>();
    //CSJ,property=Message,メッセージ
    public string Message { get; init; } = string.Empty;
}

//CSJ,class=RelinkSearchProgressInfo,再リンク検索進捗情報
public sealed class RelinkSearchProgressInfo
{
    public int Done { get; init; }
    //CSJ,property=Total,合計
    public int Total { get; init; }
    //CSJ,property=CurrentFileName,現在のファイル名
    public string CurrentFileName { get; init; } = string.Empty;
}

//CSJ,class=RelinkSearchExecutionResult,再リンク検索の実行結果
public sealed class RelinkSearchExecutionResult
{
    //CSJ,property=Summary,概要
    public RelinkResult Summary { get; init; } = new();
    //CSJ,property=Updates,更新一覧
    public List<RelinkRowUpdate> Updates { get; init; } = [];
}

//CSJ,class=RelinkResult,再リンク結果
public sealed class RelinkResult
{
    //CSJ,property=ScannedFilePathCount,探索したファイルパス数
    public int ScannedFilePathCount { get; set; }
    //CSJ,property=MissingCount,欠落件数
    public int MissingCount { get; set; }
    //CSJ,property=UpdatedCount,更新済みの件数
    public int UpdatedCount { get; set; }
    //CSJ,property=AmbiguousCount,曖昧な候補数
    public int AmbiguousCount { get; set; }
    //CSJ,property=NotFoundCount,未検出件数
    public int NotFoundCount { get; set; }
    //CSJ,property=SkippedCount,スキップ数
    public int SkippedCount { get; set; }
    //CSJ,property=FailedCount,失敗件数
    public int FailedCount { get; set; }
    //CSJ,property=ErrorMessage,エラーメッセージ
    public string? ErrorMessage { get; set; }
}

//CSJ,class=RelinkDocumentContext,再リンク文書コンテキスト
public sealed class RelinkDocumentContext
{
    //CSJ,property=YmmpPath,YMMPパス
    public string YmmpPath { get; init; } = string.Empty;
    //CSJ,property=OriginalJsonText,元のJSONテキスト
    public string OriginalJsonText { get; init; } = string.Empty;
    //CSJ,property=Rows,行一覧
    public List<RelinkRow> Rows { get; init; } = [];
    //CSJ,property=OriginalBytes,元のバイト列
    internal byte[]? OriginalBytes { get; init; }
}
