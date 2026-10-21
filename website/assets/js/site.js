/*
  Alpine.js components for the Basalt site. Loaded before Alpine itself (both
  are deferred, in order), so the registrations below exist when Alpine starts.
  Every use of localStorage, matchMedia and the clipboard is wrapped in
  try/catch: they throw in private windows, sandboxed frames and plain http.
*/
document.addEventListener('alpine:init', function () {
  var THEME_KEY = 'basalt-theme';

  // Light or dark. Dark is the default; only a choice made with the toggle,
  // remembered in localStorage, overrides it. The system preference is not
  // followed.
  Alpine.store('theme', {
    mode: 'dark',

    init: function () {
      var saved = null;
      try { saved = localStorage.getItem(THEME_KEY); } catch (error) { saved = null; }

      this.mode = saved === 'light' ? 'light' : 'dark';
      this.apply();
    },

    toggle: function () {
      this.mode = this.mode === 'dark' ? 'light' : 'dark';
      try { localStorage.setItem(THEME_KEY, this.mode); } catch (error) { /* choice lasts for this page only */ }
      this.apply();
    },

    apply: function () {
      document.documentElement.setAttribute('data-bs-theme', this.mode);
    }
  });

  // Search box, category buttons and the expand-all switch of the features
  // page. Cards are plain HTML (readable without JavaScript); this only
  // decides which of them are shown.
  Alpine.data('featureFilter', function () {
    return {
      query: '',
      category: 'all',
      expanded: false,

      matches: function (card) {
        if (this.category !== 'all' && card.dataset.cat !== this.category) { return false; }
        var terms = this.query.toLowerCase().split(/\s+/).filter(Boolean);
        var haystack = card.dataset.search || '';
        return terms.every(function (term) { return haystack.indexOf(term) !== -1; });
      },

      groupVisible: function (group) {
        var cards = Array.prototype.slice.call(group.querySelectorAll('[data-feature]'));
        return cards.some(function (card) { return this.matches(card); }, this);
      },

      get total() {
        return this.$root.querySelectorAll('[data-feature]').length;
      },

      get visible() {
        var cards = Array.prototype.slice.call(this.$root.querySelectorAll('[data-feature]'));
        return cards.filter(function (card) { return this.matches(card); }, this).length;
      },

      get filtered() {
        return this.query.trim() !== '' || this.category !== 'all';
      },

      reset: function () {
        this.query = '';
        this.category = 'all';
      },

      setExpanded: function (open) {
        this.expanded = open;
        this.$root.querySelectorAll('details').forEach(function (details) { details.open = open; });
      },

      focusSearch: function (event) {
        var target = event.target;
        var typing = target && (target.tagName === 'INPUT' || target.tagName === 'TEXTAREA' || target.isContentEditable);
        if (typing) { return; }
        event.preventDefault();
        this.$refs.search.focus();
      }
    };
  });

  // Copy button of a code block. Falls back to a hidden textarea where the
  // asynchronous clipboard is missing (plain http, older browsers).
  Alpine.data('codeBlock', function () {
    return {
      copied: false,
      failed: false,

      copy: function () {
        var text = this.$refs.code.innerText;
        var done = function (ok) {
          this.copied = ok;
          this.failed = !ok;
          setTimeout(function () { this.copied = false; this.failed = false; }.bind(this), 1800);
        }.bind(this);

        try {
          if (navigator.clipboard && navigator.clipboard.writeText) {
            navigator.clipboard.writeText(text).then(function () { done(true); }, function () { done(this.legacyCopy(text)); }.bind(this));
            return;
          }
        } catch (error) { /* fall through to the legacy path */ }
        done(this.legacyCopy(text));
      },

      legacyCopy: function (text) {
        try {
          var area = document.createElement('textarea');
          area.value = text;
          area.setAttribute('readonly', '');
          area.style.position = 'fixed';
          area.style.opacity = '0';
          document.body.appendChild(area);
          area.select();
          var ok = document.execCommand('copy');
          document.body.removeChild(area);
          return ok;
        } catch (error) { return false; }
      }
    };
  });

  // Operating system switch for the setup commands; starts on the visitor's system.
  Alpine.data('osTabs', function () {
    return {
      os: 'unix',
      init: function () {
        try {
          if (/Windows/i.test(navigator.userAgent)) { this.os = 'windows'; }
        } catch (error) { /* keep the default */ }
      }
    };
  });
});
