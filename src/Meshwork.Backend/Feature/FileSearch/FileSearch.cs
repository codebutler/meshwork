//
// FileSearch.cs:
//
// Authors:
//   Eric Butler <eric@extremeboredom.net>
//
// (C) 2007 FileFind.net (http://filefind.net)
//

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Meshwork.Backend.Core;
using Meshwork.Backend.Core.Protocol;
using Meshwork.Common;
using Meshwork.Common.Serialization;

namespace Meshwork.Backend.Feature.FileSearch
{
	public delegate void NewResultsEventHandler (FileSearch search, SearchResult[] results);

	public class FileSearch
	{
	    private Core.Core core;
	    string name;
		string query;
		bool filtersEnabled;
		List<FileSearchFilter> filters;
		List<string> networkIds;
		[NonSerialized] List<SearchResult> results;
		[NonSerialized] Dictionary<string, List<SearchResult>> allFileResults;

		int id;

		public event NewResultsEventHandler NewResults;
		public event EventHandler ClearedResults;

		public FileSearch () : this(null)
		{
		}

		public FileSearch (Core.Core core)
		{
		    this.core = core;
		    filters = new List<FileSearchFilter>();
			networkIds = new List<string>();

			results = new List<SearchResult>();
			allFileResults = new Dictionary<string, List<SearchResult>>();

			id = Random.Shared.Next();
		}

		internal void AttachCore (Core.Core core)
		{
			if (core != null) {
				this.core = core;
			}
		}

		public string Name {
			get {
				return name;
			}
			set {
				name = value;
			}
		}

		public string Query {
			get {
				return query;
			}
			set {
				if (value == null) {
					throw new ArgumentNullException();
				}
			    if (value.Trim() == string.Empty) {
			        throw new ArgumentException("Query may not be empty.");
			    }

			    query = value.ToLower();
			}
		}

		public int Id {
			get {
				return id;
			}
		}

		public bool FiltersEnabled {
			get {
				return filtersEnabled;
			}
			set {
				filtersEnabled = value;
			}
		}

		public List<FileSearchFilter> Filters {
			get {
				return filters;
			}
		}

		public List<string> NetworkIds {
			get {
				return networkIds;
			}
		}
		
		public void Repeat ()
		{
			id = Random.Shared.Next();
			lock (results) {
				results.Clear();
				allFileResults.Clear();
			}
			
			ClearedResults?.Invoke(this, EventArgs.Empty);
			
			foreach (var network in core.Networks) {
				if (networkIds.Count == 0 || networkIds.IndexOf(network.NetworkID) > -1) { 
					network.FileSearch(this);
				}
			}
		}

	    [DontSerialize]
	    public IList<SearchResult> Results {
			get {
				lock (results) {
					return results.ToArray();
				}
			}
		}

	    [DontSerialize]
	    public ReadOnlyDictionary<string,List<SearchResult>> AllFileResults {
			get {
				lock (results) {
					return new ReadOnlyDictionary<string,List<SearchResult>>(new Dictionary<string, List<SearchResult>>(allFileResults));
				}
			}
		}

		public void AppendResults (Node node, SearchResultInfo resultInfo)
		{
			var newResults = new List<SearchResult>();

			if (resultInfo.SearchId != id) {
				throw new ArgumentException("Results are for a different search.");
			}

			lock (results) {
				if (resultInfo.Directories != null) {
					foreach (var dir in resultInfo.Directories) {
						if (string.IsNullOrWhiteSpace(dir)) {
							continue;
						}
						var directoryResult = new SearchResult(this, node, dir);
						results.Add(directoryResult);
						newResults.Add(directoryResult);
					}
				}

				if (resultInfo.Files != null) {
					foreach (var file in resultInfo.Files) {
						if (file == null || string.IsNullOrWhiteSpace(file.Name)) {
							continue;
						}
						var result = new SearchResult(this, node, file);
						results.Add(result);
						newResults.Add(result);

						if (!string.IsNullOrEmpty(file.InfoHash)) {
							if (!allFileResults.ContainsKey(file.InfoHash)) {
								allFileResults[file.InfoHash] = new List<SearchResult>();
							}
							allFileResults[file.InfoHash].Add(result);
						}
					}
				}
			}
			
			if (newResults.Count > 0) {
				NewResults?.Invoke(this, newResults.ToArray());
			}
		}

		public bool CheckAllFilters (SearchResult result)
		{
			foreach (var filter in filters) {
				if (!filter.Check(result)) {
					return false;
				}
			}
			return true;
		}
	}
}
